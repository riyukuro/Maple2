using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Xml;
using System.Xml.Linq;
using M2dXmlGenerator;
using Maple2.Database.Extensions;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Enum;
using Maple2.File.Parser.Xml;
using Maple2.File.Parser.Xml.Table;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Tools.Extensions;
using DayOfWeek = System.DayOfWeek;
using AllianceType = Maple2.Model.Enum.AllianceType;
using ChatSticker = Maple2.File.Parser.Xml.Table.ChatSticker;
using DungeonCooldownType = Maple2.Model.Enum.DungeonCooldownType;
using DungeonGroupType = Maple2.Model.Enum.DungeonGroupType;
using DungeonPlayType = Maple2.Model.Enum.DungeonPlayType;
using ExpType = Maple2.Model.Enum.ExpType;
using GuildBuff = Maple2.File.Parser.Xml.Table.GuildBuff;
using GuildNpc = Maple2.File.Parser.Xml.Table.GuildNpc;
using GuildNpcType = Maple2.Model.Enum.GuildNpcType;
using InteractObject = Maple2.File.Parser.Xml.Table.InteractObject;
using ItemOptionConstant = Maple2.Model.Metadata.ItemOptionConstant;
using FunctionCubeRoot = Maple2.File.Parser.Xml.Object.FunctionCubeRoot;
using ItemSocket = Maple2.File.Parser.Xml.Table.ItemSocket;
using SkillObject = Maple2.File.Parser.Xml.Object.SkillObject;
using Spawner = Maple2.File.Parser.Xml.Object.Spawner;
using JobTable = Maple2.Model.Metadata.JobTable;
using MagicPath = Maple2.Model.Metadata.MagicPath;
using MasteryType = Maple2.Model.Enum.MasteryType;
using MeretMarketCategory = Maple2.File.Parser.Xml.Table.MeretMarketCategory;
using WeddingHall = Maple2.File.Parser.Xml.Table.WeddingHall;
using WeddingPackage = Maple2.Model.Metadata.WeddingPackage;
using WeddingReward = Maple2.Model.Metadata.WeddingReward;
using WeddingSkill = Maple2.Model.Metadata.WeddingSkill;
using WeddingSkillType = Maple2.Model.Metadata.WeddingSkillType;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.File.Ingest.Mapper;

public class TableMapper : TypeMapper<TableMetadata> {
    private readonly TableParser parser;
    private readonly ItemOptionParser optionParser;
    private readonly string language;
    // The region the data is ingested for (LOCALE): the client of that region reads its strings from its own
    // language's folder (StringDirectory).
    private readonly string locale;
    private readonly M2dReader xmlReader;
    // The Xml pack of the client that is played, when it is not the data folder's (MS2_PLAYED_CLIENT_XML).
    private readonly M2dReader? playedReader;
    private readonly PlayedTables tables;
    // The server pack (Server.m2d), for the attributes only its copy of a table has (enchant scroll rates).
    private readonly M2dReader? serverReader;

    public TableMapper(M2dReader xmlReader, string language, M2dReader? playedReader = null, M2dReader? serverReader = null,
                       string locale = Maple2.Tools.Locale.Default) {
        this.xmlReader = xmlReader;
        this.locale = locale;
        this.playedReader = playedReader;
        this.serverReader = serverReader;
        parser = PackTables.NewParser(xmlReader, language);
        tables = new PlayedTables(xmlReader, playedReader, language, parser);
        optionParser = new ItemOptionParser(xmlReader);
        this.language = language;
    }

    protected override IEnumerable<TableMetadata> Map() {
        yield return new TableMetadata { Name = TableNames.CHAT_EMOTICON, Table = ParseChatSticker() };
        yield return new TableMetadata { Name = TableNames.DEFAULT_ITEMS, Table = ParseDefaultItems() };
        yield return new TableMetadata { Name = TableNames.ITEM_BREAK_INGREDIENT, Table = ParseItemBreakIngredient() };
        yield return new TableMetadata { Name = TableNames.ITEM_GEMSTONE_UPGRADE, Table = ParseItemGemstoneUpgrade() };
        yield return new TableMetadata { Name = TableNames.ITEM_EXTRACTION, Table = ParseItemExtraction() };
        yield return new TableMetadata { Name = TableNames.ITEM_ENCHANT_TRANSFORM, Table = ParseItemEnchantTransform() };
        yield return new TableMetadata { Name = TableNames.CHARACTER_ABILITY, Table = ParseCharacterAbility() };
        yield return new TableMetadata { Name = TableNames.CLUB_BUFF, Table = ParseClubBuff() };
        yield return new TableMetadata { Name = TableNames.UGC_CUBE_CATEGORY, Table = ParseUgcCubeCategory() };
        yield return new TableMetadata { Name = TableNames.ENCHANT_SCROLL_RECIPE, Table = ParseEnchantScrollRecipe() };
        yield return new TableMetadata { Name = TableNames.FAME, Table = ParseFame() };
        yield return new TableMetadata { Name = TableNames.DARK_STREAM, Table = ParseDarkStream() };
        yield return new TableMetadata { Name = TableNames.ARCADE_GAME, Table = ParseArcadeGame() };
        yield return new TableMetadata { Name = TableNames.DUNGEON_SEASON, Table = ParseDungeonSeason() };
        yield return new TableMetadata { Name = TableNames.PET_EVOLUTION, Table = ParsePetEvolution() };
        yield return new TableMetadata { Name = TableNames.PET_EXP, Table = ParsePetExp() };
        yield return new TableMetadata { Name = TableNames.REACTOR, Table = ParseReactor() };
        yield return new TableMetadata { Name = TableNames.JOB, Table = ParseJobTable() };
        yield return new TableMetadata { Name = TableNames.MAGIC_PATH, Table = ParseMagicPath() };
        yield return new TableMetadata { Name = TableNames.INSTRUMENT_CATEGORY_INFO, Table = ParseInstrument() };
        yield return new TableMetadata { Name = TableNames.INTERACT_OBJECT, Table = ParseInteractObject() };
        yield return new TableMetadata { Name = TableNames.ITEM_LAPENSHARD_UPGRADE, Table = ParseLapenshardUpgradeTable() };
        yield return new TableMetadata { Name = TableNames.ITEM_SOCKET, Table = ParseItemSocketTable() };
        yield return new TableMetadata { Name = TableNames.MASTERY_RECIPE, Table = ParseMasteryRecipe() };
        yield return new TableMetadata { Name = TableNames.MASTERY, Table = ParseMasteryReward() };
        yield return new TableMetadata { Name = TableNames.MASTERYT_DIFFERENTIAL_FACTOR, Table = ParseMasteryDifferentialFactor() };
        yield return new TableMetadata { Name = TableNames.GUILD, Table = ParseGuildTable() };
        yield return new TableMetadata { Name = TableNames.VIP, Table = ParsePremiumClubTable() };
        yield return new TableMetadata { Name = TableNames.COLOR_PALETTE, Table = ParseColorPaletteTable() };
        yield return new TableMetadata { Name = TableNames.MERET_MARKET_CATEGORY, Table = ParseMeretMarketCategoryTable() };
        yield return new TableMetadata { Name = TableNames.SHOP_BEAUTY_COUPON, Table = ParseShopBeautyCouponTable() };
        yield return new TableMetadata { Name = TableNames.SHOP_FURNISHING, Table = ParseFurnishingShopTable() };
        yield return new TableMetadata { Name = TableNames.GACHA_INFO, Table = ParseGachaInfoTable() };
        yield return new TableMetadata { Name = TableNames.NAME_TAG_SYMBOL, Table = ParseInsigniaTable() };
        yield return new TableMetadata { Name = TableNames.EXP, Table = ParseExpTable() };
        yield return new TableMetadata { Name = TableNames.COMMON_EXP, Table = ParseCommonExpTable() };
        yield return new TableMetadata { Name = TableNames.UGC_DESIGN, Table = ParseUgcDesignTable() };
        yield return new TableMetadata { Name = TableNames.LEARNING_QUEST, Table = ParseLearningQuestTable() };
        yield return new TableMetadata { Name = TableNames.BLACK_MARKET_TABLE, Table = ParseBlackMarketTable() };
        yield return new TableMetadata { Name = TableNames.CHANGE_JOB, Table = ParseChangeJobTable() };
        yield return new TableMetadata { Name = TableNames.CHAPTER_BOOK, Table = ParseChapterBookTable() };
        yield return new TableMetadata { Name = TableNames.FIELD_MISSION, Table = ParseFieldMissionTable() };
        yield return new TableMetadata { Name = TableNames.WORLD_MAP, Table = ParseWorldMapTable() };
        yield return new TableMetadata { Name = TableNames.SURVIVAL_SKIN_INFO, Table = ParseSurvivalSkinTable() };
        yield return new TableMetadata { Name = TableNames.MAPLE_SURVIVAL, Table = ParseMapleSurvivalTable() };
        yield return new TableMetadata { Name = TableNames.BANNER, Table = ParseBanner() };
        yield return new TableMetadata { Name = TableNames.MASTERY_UGC_HOUSING, Table = ParseMasteryUgcHousingTable() };
        yield return new TableMetadata { Name = TableNames.UGC_HOUSING_POINT_REWARD, Table = ParseUgcHousingPointRewardTable() };
        yield return new TableMetadata { Name = TableNames.REWARD_CONTENT, Table = ParseRewardContentTable() };
        yield return new TableMetadata { Name = TableNames.SEASON_DATA, Table = ParseSeasonDataTable() };
        yield return new TableMetadata { Name = TableNames.SMART_PUSH, Table = ParseSmartPushTable() };
        yield return new TableMetadata { Name = TableNames.RANK_DUEL_GRADE, Table = ParseRankDuelGradeTable() };
        yield return new TableMetadata { Name = TableNames.INDIVIDUAL_ARENA, Table = ParseIndividualArenaTable() };
        yield return new TableMetadata { Name = TableNames.AUTO_ACTION, Table = ParseAutoActionTable() };
        yield return new TableMetadata { Name = TableNames.MAID_PROPERTY, Table = ParseMaidTable() };
        yield return new TableMetadata { Name = TableNames.FIELD_METADATA, Table = ParseFieldMetaTable() };
        yield return new TableMetadata { Name = TableNames.WEAPON_ACTION, Table = ParseWeaponAction() };
        yield return new TableMetadata { Name = TableNames.QUEST_MASK_NPC, Table = ParseQuestMaskNpcTable() };
        yield return new TableMetadata { Name = TableNames.QUEST_MASK_PORTAL, Table = ParseQuestMaskPortalTable() };
        yield return new TableMetadata { Name = TableNames.CUBE_TRAP, Table = ParseCubeTrapTable() };
        yield return new TableMetadata { Name = TableNames.STRING_COMMON, Table = ParseInventoryTabNames() };
        yield return new TableMetadata { Name = TableNames.GUILD_RANK_NAMES, Table = ParseGuildRankNames() };
        yield return new TableMetadata { Name = TableNames.ITEM_NAMES, Table = ParseItemNames() };
        yield return new TableMetadata { Name = TableNames.USER_CONDITION_EVENT, Table = ParseUserConditionEventTable() };
        yield return new TableMetadata { Name = TableNames.PAYBACK, Table = ParsePayback() };
        yield return new TableMetadata { Name = TableNames.MENTORING_CONFIG, Table = ParseMentoringConfig() };
        yield return new TableMetadata { Name = TableNames.SKILL_SET, Table = ParseSkillSetTable() };
        yield return new TableMetadata { Name = TableNames.SKILL_TIER, Table = ParseSkillTierTable() };

        // Marriage/Wedding
        yield return new TableMetadata { Name = TableNames.WEDDING, Table = ParseWeddingTable() };

        // Prestige
        yield return new TableMetadata { Name = TableNames.PRESTIGE_LEVEL_ABILITY, Table = ParsePrestigeLevelAbilityTable() };
        yield return new TableMetadata { Name = TableNames.PRESTIGE_LEVEL_REWARD, Table = ParsePrestigeLevelRewardTable() };
        yield return new TableMetadata { Name = TableNames.PRESTIGE_MISSION, Table = ParsePrestigeMissionTable() };

        yield return new TableMetadata { Name = TableNames.FISHING_ROD, Table = ParseFishingRod() };
        // Scroll
        yield return new TableMetadata { Name = TableNames.ENCHANT_SCROLL, Table = ParseEnchantScrollTable() };
        yield return new TableMetadata { Name = TableNames.ITEM_REMAKE_SCROLL, Table = ParseItemRemakeScrollTable() };
        yield return new TableMetadata { Name = TableNames.ITEM_REPACKING_SCROLL, Table = ParseItemRepackingScrollTable() };
        yield return new TableMetadata { Name = TableNames.ITEM_SOCKET_SCROLL, Table = ParseItemSocketScrollTable() };
        yield return new TableMetadata { Name = TableNames.ITEM_EXCHANGE_SCROLL, Table = ParseItemExchangeScrollTable() };
        // ItemOption
        yield return new TableMetadata { Name = TableNames.ITEM_OPTION_CONSTANT, Table = ParseItemOptionConstant() };
        yield return new TableMetadata { Name = TableNames.ITEM_OPTION_RANDOM, Table = ParseItemOptionRandom() };
        yield return new TableMetadata { Name = TableNames.ITEM_OPTION_STATIC, Table = ParseItemOptionStatic() };
        yield return new TableMetadata { Name = TableNames.ITEM_OPTION_PICK, Table = ParseItemOptionPick() };
        yield return new TableMetadata { Name = TableNames.ITEM_OPTION_VARIATION, Table = ParseItemVariation() };
        yield return new TableMetadata { Name = TableNames.CLIENT_ITEM_OPTION, Table = ClientItemOptions.Table(playedReader, xmlReader) };

        foreach ((string type, ItemEquipVariationTable table) in ParseItemEquipVariation()) {
            yield return new TableMetadata { Name = TableNames.ItemOptionVariationTableNames[type], Table = table };
        }
        // SetItemOption
        yield return new TableMetadata { Name = TableNames.SET_ITEM, Table = ParseSetItem() };

        //Dungeon
        yield return new TableMetadata { Name = TableNames.DUNGEON_ROOM, Table = ParseDungeonRoom() };
        yield return new TableMetadata { Name = TableNames.DUNGEON_RANK_REWARD, Table = ParseDungeonRankReward() };
        yield return new TableMetadata { Name = TableNames.DUNGEON_CONFIG, Table = ParseDungeonConfigTable() };
        yield return new TableMetadata { Name = TableNames.DUNGEON_MISSION, Table = ParseDungeonMissionTable() };
        yield return new TableMetadata { Name = TableNames.DUNGEON_ROUND_DATA, Table = ParseDungeonRoundDataTable() };
    }

    private ChatStickerTable ParseChatSticker() {
        var results = new Dictionary<int, ChatStickerMetadata>();
        foreach ((int id, ChatSticker sticker) in parser.ParseChatSticker()) {
            results[id] = new ChatStickerMetadata(
                Id: id,
                GroupId: sticker.group_id);
        }

        return new ChatStickerTable(results);
    }

    private DefaultItemsTable ParseDefaultItems() {
        var common = new Dictionary<EquipSlot, int[]>();
        var job = new Dictionary<JobCode, IReadOnlyDictionary<EquipSlot, int[]>>();

        foreach (IGrouping<int, (int JobCode, string Slot, IList<DefaultItems.Item> Items)> groups in parser.ParseDefaultItems().GroupBy(entry => entry.JobCode)) {
            var equips = new Dictionary<EquipSlot, int[]>();
            foreach ((_, string slot, IList<DefaultItems.Item> items) in groups) {
                var equipSlot = Enum.Parse<EquipSlot>(slot);

                List<int> itemIds = items.Select(item => item.id).ToList();
                Dictionary<EquipSlot, int[]> dict = groups.Key == 0 ? common : equips;
                if (dict.Remove(equipSlot, out int[]? existingIds)) {
                    itemIds.AddRange(existingIds);
                }
                dict.Add(equipSlot, itemIds.Distinct().Order().ToArray());
            }

            if (equips.Count > 0) {
                job.Add((JobCode) groups.Key, equips);
            }
        }

        return new DefaultItemsTable(common, job);
    }

    // The played client lists what dismantling gives in its own table/itembreakingredient.xml: an item only the client
    // lists is added, an item both list takes the client's ingredients (row for row by feature and locale, so the filter
    // picks among an item's rows as before), an item only the data folder lists stays. Same locale as the data folder: the data folder's table alone.
    private ItemBreakTable ParseItemBreakIngredient() {
        XmlDocument? client = ClientListedRows.PlayedTableForLocale(playedReader, "itembreakingredient.xml",
            Maple2.File.Parser.Tools.Sanitizer.RemoveEmpty);
        ItemBreakTable table = ItemBreaks(xmlReader.GetString(xmlReader.GetEntry("table/itembreakingredient.xml")), client, PackTables.Locale,
            out ClientListedRows.Counts? counts);
        ReportClientListed("itembreakingredient.xml", counts);
        return table;
    }

    public static ItemBreakTable ItemBreaks(string packXml, XmlDocument? client, string packLocale, out ClientListedRows.Counts? counts) {
        var results = new Dictionary<int, IReadOnlyList<ItemBreakTable.Ingredient>>();
        ItemBreakIngredientRoot root = ClientListedRows.Read<ItemBreakIngredientRoot>(packXml, client, "item", "ItemID",
            Maple2.File.Parser.Tools.Sanitizer.RemoveEmpty, packLocale, out counts);
        foreach (ItemBreakIngredient item in root.item) {
            int itemId = item.ItemID;
            var ingredients = new List<ItemBreakTable.Ingredient>();
            if (item.IngredientItemID1 > 0 && item.IngredientCount1 > 0) {
                ingredients.Add(new ItemBreakTable.Ingredient(item.IngredientItemID1, item.IngredientCount1));
            }
            if (item.IngredientItemID2 > 0 && item.IngredientCount2 > 0) {
                ingredients.Add(new ItemBreakTable.Ingredient(item.IngredientItemID2, item.IngredientCount2));
            }
            if (item.IngredientItemID3 > 0 && item.IngredientCount3 > 0) {
                ingredients.Add(new ItemBreakTable.Ingredient(item.IngredientItemID3, item.IngredientCount3));
            }

            results.Add(itemId, ingredients);
        }

        return new ItemBreakTable(results);
    }

    private GemstoneUpgradeTable ParseItemGemstoneUpgrade() {
        var results = new Dictionary<int, GemstoneUpgradeTable.Entry>();
        var dropped = new List<string>();
        foreach ((int itemId, ItemGemstoneUpgrade upgrade) in parser.ParseItemGemstoneUpgrade()) {
            var ingredients = new List<GemstoneUpgradeTable.Ingredient>();
            Add(upgrade.IngredientItemID1, upgrade.IngredientCount1);
            Add(upgrade.IngredientItemID2, upgrade.IngredientCount2);
            Add(upgrade.IngredientItemID3, upgrade.IngredientCount3);
            Add(upgrade.IngredientItemID4, upgrade.IngredientCount4);

            void Add(string[]? value, int count) {
                if (!AddGemstoneUpgradeIngredient(ingredients, value, count)) {
                    dropped.Add($"{itemId}: {string.Join(':', value!)} x {count}");
                }
            }

            results.Add(itemId, new GemstoneUpgradeTable.Entry(upgrade.GemLevel, upgrade.NextItemID, ingredients, upgrade.EquipPart));
        }

        DroppedRows.Log("itemgemstoneupgrade.xml", "ingredients left out, of no count or no item", dropped);
        return new GemstoneUpgradeTable(results);
    }

    // "id:Tag" or a bare item id (CItemGemStoneUpgradeTable splits at ':', the id first, then the tag if any).
    // False when the row names an ingredient that cannot be asked for.
    private static bool AddGemstoneUpgradeIngredient(List<GemstoneUpgradeTable.Ingredient> ingredients, string[]? value, int count) {
        if (value == null || value.All(string.IsNullOrWhiteSpace)) {
            return true;
        }
        int.TryParse(value[0], out int itemId);
        ItemTag tag = value.Length > 1 ? Enum.Parse<ItemTag>(value[1]) : ItemTag.None;
        if (count <= 0 || tag == ItemTag.None && itemId == 0) {
            return false;
        }
        ingredients.Add(new GemstoneUpgradeTable.Ingredient(tag, count, itemId));
        return true;
    }

    private ItemExtractionTable ParseItemExtraction() {
        var results = new Dictionary<int, ItemExtractionTable.Entry>();
        foreach ((int targetItemId, ItemExtraction item) in parser.ParseItemExtraction()) {
            results.Add(targetItemId, new ItemExtractionTable.Entry(item.TargetItemID, item.TryCount, item.ScrollCount, item.ResultItemID));
        }
        if (playedReader == null) {
            return new ItemExtractionTable(results);
        }

        // With a played client the rows are its table's (ClientTableRows.ItemExtraction): the item tooltip and the
        // extraction dialog list only those, so the server extracts an item only where the client shows it can.
        Dictionary<int, ItemExtractionTable.Entry> client = PlayedItemExtraction(playedReader, xmlReader, out int skipped);
        Console.WriteLine(ClientTableRows.Compare(client, results,
                ("TryCount", entry => entry.TryCount), ("ScrollCount", entry => entry.ScrollCount), ("ResultItemID", entry => entry.ResultItemId))
            .Line("itemextraction") + $"; {skipped} rows with no scroll count skipped");
        return new ItemExtractionTable(client);
    }

    // The client's extraction rows (the played client's table, else the pack's) as the server's entries; the item
    // mapper takes its glamour forge counts from the same rows.
    public static Dictionary<int, ItemExtractionTable.Entry> PlayedItemExtraction(M2dReader played, M2dReader pack, out int skipped) {
        return ClientTableRows.ItemExtraction(ClientTableFiles.Root(played, pack, ClientTableRows.ItemExtractionFile), out skipped)
            .ToDictionary(entry => entry.Key, entry => new ItemExtractionTable.Entry(entry.Value.TargetItemId, entry.Value.TryCount,
                entry.Value.ScrollCount, entry.Value.ResultItemId));
    }

    // table/reactor.xml and table/reactorstate.xml (the parser has no reader for them). Several locales reuse a
    // reactor id, so the rows are filtered by feature and locale as the client does.
    private ReactorTable ParseReactor() {
        return ReactorTableReader.Read(
            xmlReader.GetXmlDocument(xmlReader.GetEntry("table/reactor.xml")),
            xmlReader.GetXmlDocument(xmlReader.GetEntry("table/reactorstate.xml")),
            node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale")));
    }

    // The parser has no reader for this table, so the rows are read as XML.
    private CharacterAbilityTable ParseCharacterAbility() {
        XmlDocument document = xmlReader.GetXmlDocument(xmlReader.GetEntry("table/characterability.xml"));
        return new CharacterAbilityTable(ReadCharacterAbilities(document,
            node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"))));
    }

    public static Dictionary<int, CharacterAbilityTable.Entry> ReadCharacterAbilities(XmlDocument document, Func<XmlElement, bool> keep) {
        var results = new Dictionary<int, CharacterAbilityTable.Entry>();
        XmlNodeList? nodes = document.SelectNodes("/ms2/ability");
        if (nodes == null) {
            return results;
        }

        foreach (XmlElement node in nodes.OfType<XmlElement>()) {
            if (!keep(node)) {
                continue;
            }

            int id = int.Parse(node.GetAttribute("id"), CultureInfo.InvariantCulture);
            results[id] = new CharacterAbilityTable.Entry(
                Id: id,
                CategoryId: ParseIntOr(node.GetAttribute("categoryID")),
                RequireLevel: (short) ParseIntOr(node.GetAttribute("requireLevel")),
                AdditionalEffectId: ParseIntOr(node.GetAttribute("additionalEffectID")),
                AdditionalEffectLevel: (short) ParseIntOr(node.GetAttribute("additionalEffectLevel")));
        }
        return results;

        int ParseIntOr(string value) => string.IsNullOrEmpty(value) ? 0 : int.Parse(value, CultureInfo.InvariantCulture);
    }

    // The parser has no reader for this table, so the rows are read as XML.
    private UgcCubeCategoryTable ParseUgcCubeCategory() {
        return new UgcCubeCategoryTable(ReadUgcCubeCategories(xmlReader.GetXmlDocument(xmlReader.GetEntry("table/ugccubedefaultcategory.xml"))));
    }

    // Each <list>: categoryIndex (0 when not given) and requireHousingLevel (1 when not given, the Interior default,
    // ugccubecategorytable.cpp:99), as UGCCubeCategoryTable::LoadInteriors reads them; a later row replaces an earlier one.
    public static Dictionary<int, int> ReadUgcCubeCategories(XmlDocument document) {
        var results = new Dictionary<int, int>();
        foreach (XmlElement node in document.SelectNodes("/ms2/list")?.OfType<XmlElement>() ?? []) {
            string category = node.GetAttribute("categoryIndex");
            string level = node.GetAttribute("requireHousingLevel");
            results[string.IsNullOrEmpty(category) ? 0 : int.Parse(category, CultureInfo.InvariantCulture)] =
                string.IsNullOrEmpty(level) ? 1 : int.Parse(level, CultureInfo.InvariantCulture);
        }
        return results;
    }

    // The parser has no reader for this table, so the rows are read as XML. The client reads every row and
    // tests no feature or locale (clubcommon.cpp:1419-1432).
    private ClubBuffTable ParseClubBuff() {
        return new ClubBuffTable(ReadClubBuffs(xmlReader.GetXmlDocument(xmlReader.GetEntry("table/clubbuff.xml"))));
    }

    public static Dictionary<int, ClubBuffTable.Entry> ReadClubBuffs(XmlDocument document) {
        var results = new Dictionary<int, ClubBuffTable.Entry>();
        XmlNodeList? nodes = document.SelectNodes("/ms2/clubBuff");
        if (nodes == null) {
            return results;
        }

        foreach (XmlElement node in nodes.OfType<XmlElement>()) {
            // The effect id is stored with a space after it.
            int id = int.Parse(node.GetAttribute("id").Trim(), CultureInfo.InvariantCulture);
            results[id] = new ClubBuffTable.Entry(
                Id: id,
                AdditionalEffectId: int.Parse(node.GetAttribute("additionalEffectId").Trim(), CultureInfo.InvariantCulture),
                AdditionalEffectLevel: int.Parse(node.GetAttribute("additionalEffectLevel").Trim(), CultureInfo.InvariantCulture));
        }
        return results;
    }

    // The parser has no reader for this table, so the rows are read as XML. The client skips the rows its
    // feature or locale filter refuses (IsElementAvailable) and a row without a reward scroll, and keys the
    // rest by id (CEnchantScrollTable::LoadRecipes, CEnchantScrollRecipe::Read). The played client's file wins
    // when it has one: the KMS2 data pack carries the file without rows.
    // The parser has no reader for this table either; the played client's file wins as for the recipes above.
    private PaybackTable ParsePayback() {
        foreach (M2dReader? reader in new[] { playedReader, xmlReader }) {
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = reader?.Files.FirstOrDefault(file => file.Name == $"table/{TableNames.PAYBACK}");
            if (reader == null || entry == null) {
                continue;
            }
            PaybackTable table = ReadPayback(reader.GetXmlDocument(entry));
            Console.WriteLine($"{TableNames.PAYBACK}: {table.Levels.Count} rows");
            return table;
        }
        return PaybackTable.Empty;
    }

    // The skills each skill level tier raises, from the played client's file, else the data pack's.
    private SkillTierTable ParseSkillTierTable() {
        foreach (M2dReader? reader in new[] { playedReader, xmlReader }) {
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = reader?.Files.FirstOrDefault(file => file.Name == $"table/{TableNames.SKILL_TIER}");
            if (reader == null || entry == null) {
                continue;
            }
            SkillTierTable table = ReadSkillTiers(reader.GetXmlDocument(entry));
            Console.WriteLine($"{TableNames.SKILL_TIER}: {table.Tiers.Count} tiers ({(reader == playedReader ? "the played client's" : "the data pack's")})");
            return table;
        }
        return SkillTierTable.Empty;
    }

    // LoadItemOptionSkillTier (skilltieroptionmanager.cpp:154): rows the feature and locale filter keep
    // (IsElementAvailable) that name a skill, a later row of an id replacing an earlier one (CAtlMap::SetAt).
    public static SkillTierTable ReadSkillTiers(XmlDocument document, Func<XmlElement, bool>? available = null) {
        available ??= node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        var tiers = new Dictionary<int, int[]>();
        foreach (XmlElement node in (document.SelectNodes("/ms2/skillTier")?.OfType<XmlElement>() ?? [])) {
            if (!available(node) || !int.TryParse(node.GetAttribute("id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)) {
                continue;
            }
            int[] skills = node.GetAttribute("skillIDs").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(skill => int.TryParse(skill, NumberStyles.Integer, CultureInfo.InvariantCulture, out int skillId) ? skillId : 0)
                .Where(skillId => skillId > 0)
                .ToArray();
            if (skills.Length > 0) {
                tiers[id] = skills;
            }
        }
        return new SkillTierTable(tiers);
    }

    // The parser has no reader for this table either; the played client's file wins, as it is the one the client
    // loads (the KR file has sets 99911001-99911011 and the wedding sets the data pack's lacks).
    private SkillSetTable ParseSkillSetTable() {
        foreach (M2dReader? reader in new[] { playedReader, xmlReader }) {
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = reader?.Files.FirstOrDefault(file => file.Name == $"table/{TableNames.SKILL_SET}");
            if (reader == null || entry == null) {
                continue;
            }
            SkillSetTable table = ReadSkillSets(reader.GetXmlDocument(entry), out int dropped);
            Console.WriteLine($"{TableNames.SKILL_SET}: {table.Entries.Count} sets ({(reader == playedReader ? "the played client's" : "the data pack's")}; {dropped} rows whose ids and levels differ in count left out)");
            return table;
        }
        return SkillSetTable.Empty;
    }

    // CSkillSetTable::Load (commonfiles/skillset.cpp:131-178): rows the feature and locale filter keep
    // (IsElementAvailable), keyed by id, a later row replacing an earlier one; skillIDs with skillLevels and
    // learnSkillIDs with learnSkillLevels, split at commas. The client gives up the whole table at a row whose two
    // lists differ in count; such a row is left out here (none in the KR or the data pack's file).
    public static SkillSetTable ReadSkillSets(XmlDocument document, out int dropped, Func<XmlElement, bool>? available = null) {
        available ??= node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        var sets = new Dictionary<int, SkillSetTable.Entry>();
        dropped = 0;
        foreach (XmlElement node in (document.SelectNodes("/ms2/skillSet")?.OfType<XmlElement>() ?? [])) {
            if (!available(node) || !int.TryParse(node.GetAttribute("id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)) {
                continue;
            }
            SkillSetTable.SkillLevel[]? skills = Pairs(node.GetAttribute("skillIDs"), node.GetAttribute("skillLevels"));
            SkillSetTable.SkillLevel[]? learn = Pairs(node.GetAttribute("learnSkillIDs"), node.GetAttribute("learnSkillLevels"));
            if (skills == null || learn == null) {
                dropped++;
                continue;
            }
            sets[id] = new SkillSetTable.Entry(id, skills, learn);
        }
        return new SkillSetTable(sets);

        static SkillSetTable.SkillLevel[]? Pairs(string ids, string levels) {
            int[] idList = Split(ids);
            int[] levelList = Split(levels);
            return idList.Length != levelList.Length ? null : idList.Zip(levelList, (skill, level) => new SkillSetTable.SkillLevel(skill, (short) level)).ToArray();
        }

        static int[] Split(string value) => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : 0)
            .ToArray();
    }

    // PaybackTable::Load: rows the feature and locale filter keep (IsElementAvailable), adventure_level and
    // payback_percent read as uint, a level 0 row skipped, the rest sorted by level.
    public static PaybackTable ReadPayback(XmlDocument document, Func<XmlElement, bool>? available = null) {
        available ??= node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        var levels = new List<PaybackTable.Level>();
        foreach (XmlElement node in (document.SelectNodes("/ms2/payback")?.OfType<XmlElement>() ?? [])) {
            if (!available(node)) {
                continue;
            }
            int level = ParseUint(node.GetAttribute("adventure_level"));
            if (level == 0) {
                continue;
            }
            levels.Add(new PaybackTable.Level(level, ParseUint(node.GetAttribute("payback_percent"))));
        }
        return new PaybackTable(levels.OrderBy(level => level.AdventureLevel).ToList());

        static int ParseUint(string value) => uint.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint result)
            ? (int) Math.Min(result, int.MaxValue) : 0;
    }

    // The parser has no reader for this table either; the played client's file wins as for the payback table. Without
    // the file the client keeps its constructor's values (MentoringConfigTable.Empty).
    private MentoringConfigTable ParseMentoringConfig() {
        foreach (M2dReader? reader in new[] { playedReader, xmlReader }) {
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = reader?.Files.FirstOrDefault(file => file.Name == $"table/{TableNames.MENTORING_CONFIG}");
            if (reader == null || entry == null) {
                continue;
            }
            MentoringConfigTable table = ReadMentoringConfig(reader.GetXmlDocument(entry));
            Console.WriteLine($"{TableNames.MENTORING_CONFIG}: mentor cap {table.MaxMentorDailyRewardCoin}, mentee cap {table.MaxMenteeDailyRewardCoin}, {table.AttendRewardCoins.Count} attend coins");
            return table;
        }
        return MentoringConfigTable.Empty;
    }

    // MentoringDataTable::Init: the first ms2/MentoringConfig element; each value read as uint, one that is missing or
    // not a number keeping the constructor's (0, the icon shown). isShowIcon as TinyXML's bool attribute
    // (tinyxmlhelper.cpp:211, QueryBoolAttribute): a number is true when not 0, else true or false; anything else
    // keeps it. The attend coins are its first AttendReward's RewardCoin v values in order, one that is not a number
    // read as 0.
    public static MentoringConfigTable ReadMentoringConfig(XmlDocument document) {
        MentoringConfigTable table = MentoringConfigTable.Empty;
        if (document.SelectSingleNode("/ms2/MentoringConfig") is not XmlElement config) {
            return table;
        }
        var coins = new List<int>();
        if (config.SelectSingleNode("AttendReward") is XmlElement attend) {
            foreach (XmlElement coin in attend.SelectNodes("RewardCoin")?.OfType<XmlElement>() ?? []) {
                coins.Add(ParseUint(coin.GetAttribute("v"), 0));
            }
        }
        bool showIcon = table.ShowIcon;
        if (config.HasAttribute("isShowIcon")) {
            string text = config.GetAttribute("isShowIcon").Trim();
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)) {
                showIcon = number != 0;
            } else if (bool.TryParse(text, out bool flag)) {
                showIcon = flag;
            }
        }
        int mentorReward = config.SelectSingleNode("MentorReward") is XmlElement reward ? ParseUint(reward.GetAttribute("coin"), 0) : 0;
        return new MentoringConfigTable(
            ParseUint(config.GetAttribute("maxMentorDailyRewardCoin"), table.MaxMentorDailyRewardCoin),
            ParseUint(config.GetAttribute("maxMenteeDailyRewardCoin"), table.MaxMenteeDailyRewardCoin),
            showIcon, coins, mentorReward);

        static int ParseUint(string value, int fallback) => uint.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint result)
            ? (int) Math.Min(result, int.MaxValue) : fallback;
    }

    private EnchantScrollRecipeTable ParseEnchantScrollRecipe() {
        foreach (M2dReader? reader in new[] { playedReader, xmlReader }) {
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = reader?.Files.FirstOrDefault(file => file.Name == "table/enchantscrollrecipe.xml");
            if (reader == null || entry == null) {
                continue;
            }
            return new EnchantScrollRecipeTable(ReadEnchantScrollRecipes(reader.GetXmlDocument(entry)));
        }
        return new EnchantScrollRecipeTable(new Dictionary<int, EnchantScrollRecipeTable.Entry>());
    }

    public static Dictionary<int, EnchantScrollRecipeTable.Entry> ReadEnchantScrollRecipes(XmlDocument document, Func<XmlElement, bool>? available = null) {
        available ??= node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        var results = new Dictionary<int, EnchantScrollRecipeTable.Entry>();
        XmlNodeList? nodes = document.SelectNodes("/ms2/recipe");
        if (nodes == null) {
            return results;
        }

        foreach (XmlElement node in nodes.OfType<XmlElement>()) {
            if (!available(node)) {
                continue;
            }

            ItemComponent? scroll = ParseItemEntry(node.GetAttribute("rewardScroll"));
            if (scroll == null) {
                continue;
            }

            var requiredItems = new List<ItemComponent>();
            var rewardItems = new List<ItemComponent>();
            for (int i = 1; i <= 5; i++) {
                if (ParseItemEntry(node.GetAttribute($"requireItem{i}")) is { } required) requiredItems.Add(required);
                if (ParseItemEntry(node.GetAttribute($"rewardItem{i}")) is { } reward) rewardItems.Add(reward);
            }

            int id = ParseIntOr(node.GetAttribute("id"));
            results[id] = new EnchantScrollRecipeTable.Entry(
                Id: id,
                RecipeType: ParseIntOr(node.GetAttribute("recipeType")),
                Slot: ParseIntOr(node.GetAttribute("slot")),
                RewardScroll: scroll,
                RequiredMeso: ParseIntOr(node.GetAttribute("requireMeso")),
                RequiredItems: requiredItems,
                RewardItems: rewardItems);
        }
        return results;

        static int ParseIntOr(string value) => string.IsNullOrWhiteSpace(value) ? 0 : int.Parse(value.Trim(), CultureInfo.InvariantCulture);
        static ItemComponent? ParseItemEntry(string value) {
            if (string.IsNullOrWhiteSpace(value)) {
                return null;
            }
            string[] parts = value.Split(',').Select(part => part.Trim()).ToArray();
            return parts.Length < 3 ? null : ParseMasteryIngredient(parts);
        }
    }

    // The parser reads none of the four files, so they are read as XML: the played client's own (CFameTable, famegradedata.cpp)
    // when LOCALE is not the data pack's region, else the data pack's. The NA pack has no row of the Georg alliance.
    private FameTable ParseFame() {
        return ReadFame(
            Table("famepickmethod.xml"),
            Table("famedef.xml"),
            FeatureLocaleFilter.Locale,
            FeatureLocaleFilter.FeatureEnabled,
            Table("fame.xml"),
            Table("famelog.xml"),
            FeatureLocaleFilter.HasLocale);

        XmlDocument Table(string name) => tables.Document(name);
    }

    // The parser does not read it. The played client's copy when there is one (the KR pack's is the same), read by
    // the name its pack spells (the client's own is table/weaponAction.xml).
    private WeaponActionTable ParseWeaponAction() {
        const string path = "table/weaponaction.xml";
        var played = playedReader?.Files.FirstOrDefault(file => file.Name.Equals(path, StringComparison.OrdinalIgnoreCase));
        return played != null
            ? ReadWeaponAction(playedReader!.GetXmlDocument(played))
            : ReadWeaponAction(xmlReader.GetXmlDocument(xmlReader.GetEntry(path)));
    }

    // CWeaponActionTable::Load (weaponactiontable.cpp:76): every <weapon> row in order, and each <allowWeapon> row's
    // comma list of left hands under its right hand (a later row of the same right hand replaces the earlier one).
    public static WeaponActionTable ReadWeaponAction(XmlDocument document) {
        var actions = new List<WeaponActionTable.Action>();
        foreach (XmlElement node in document.SelectNodes("ms2/weapon")!.OfType<XmlElement>()) {
            actions.Add(new WeaponActionTable.Action(ParseIntOrZero(node.GetAttribute("rh")), ParseIntOrZero(node.GetAttribute("lh")),
                ParseIntOrZero(node.GetAttribute("normalAttack"))));
        }
        var allows = new Dictionary<int, int[]>();
        foreach (XmlElement node in document.SelectNodes("ms2/allowWeapon")!.OfType<XmlElement>()) {
            allows[ParseIntOrZero(node.GetAttribute("rh"))] = node.GetAttribute("lh")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(ParseIntOrZero).ToArray();
        }
        return new WeaponActionTable(actions, allows);

        static int ParseIntOrZero(string value) => int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) ? number : 0;
    }

    // The client's alliance names (Parse_14021a330, commonenum.cpp:728), any case.
    private static readonly string[] AllianceNames = [
        "darkwind", "mapleunion", "lumiknight", "triaroyalguard", "greenhood",
        "mapleunion_kritiasexped", "lumiknight_kritiasexped", "greenhood_kritiasexped", "georg",
    ];

    public static AllianceType ParseAlliance(string name) {
        int index = Array.FindIndex(AllianceNames, entry => string.Equals(entry, name.Trim(), StringComparison.OrdinalIgnoreCase));
        return (AllianceType) (index + 1);
    }

    // CFameTable::LoadPickMethod (famegradedata.cpp:571): the methods of one <environment>, the one of the locale or else
    // one without a locale, whose feature is on (FUN_14028f8d0); each method only with its own feature on.
    // CFameTable::LoadFameDef (famegradedata.cpp:606): the fame rows of every available season, officerNpcKind to alliance.
    // LoadFame and LoadFameLog (famegradedata.cpp:319): the grade and log rows the feature and locale filter lets
    // through (IsElementAvailable), of a known alliance; a later row of the same alliance and grade, or of the
    // same log id, replaces the earlier one.
    public static FameTable ReadFame(XmlDocument pickMethod, XmlDocument fameDef, string locale, Func<string, bool> featureEnabled,
                                     XmlDocument? fame = null, XmlDocument? fameLog = null, Func<string, bool>? hasLocale = null) {
        XmlElement? environment = null;
        foreach (XmlElement node in (pickMethod.SelectNodes("/ms2/environment")?.OfType<XmlElement>() ?? [])) {
            string nodeLocale = node.GetAttribute("locale");
            if (!featureEnabled(node.GetAttribute("feature"))) {
                continue;
            }
            if (string.Equals(nodeLocale, locale, StringComparison.OrdinalIgnoreCase)) {
                environment = node;
                break;
            }
            if (nodeLocale.Length == 0) {
                environment ??= node;
            }
        }

        var methods = new List<FameTable.PickMethod>();
        foreach (XmlElement node in (environment?.SelectNodes("method")?.OfType<XmlElement>() ?? [])) {
            if (!featureEnabled(node.GetAttribute("feature"))) {
                continue;
            }
            int[] counts = node.GetAttribute("pickCountByRank").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(count => int.Parse(count.Trim(), CultureInfo.InvariantCulture)).ToArray();
            List<FameTable.Alliance> alliances = node.SelectNodes("alliance")!.OfType<XmlElement>()
                .Select(alliance => new FameTable.Alliance(ParseAlliance(alliance.GetAttribute("id")), ParseIntOrZero(alliance.GetAttribute("maxCount"))))
                .Where(alliance => alliance.Type != AllianceType.AnyFaction)
                .ToList();
            methods.Add(new FameTable.PickMethod(
                Combination: string.Equals(node.GetAttribute("type"), "RankAllianceCombination", StringComparison.OrdinalIgnoreCase),
                Repeat: ParseIntOrZero(node.GetAttribute("repeatType")),
                PickCountByRank: counts,
                ReloadOnAccept: ParseIntOrZero(node.GetAttribute("reloadOnAccept")),
                ReloadOnComplete: ParseIntOrZero(node.GetAttribute("reloadOnComplete")),
                Alliances: alliances));
        }

        var officers = new Dictionary<int, AllianceType>();
        foreach (XmlElement node in (fameDef.SelectNodes("/ms2/season")?.OfType<XmlElement>() ?? []).Where(Available)
                     .SelectMany(season => season.SelectNodes("fame")!.OfType<XmlElement>())) {
            int kind = ParseIntOrZero(node.GetAttribute("officerNpcKind"));
            AllianceType alliance = ParseAlliance(node.GetAttribute("alliance"));
            if (kind != 0 && alliance != AllianceType.AnyFaction) {
                officers[kind] = alliance;
            }
        }

        bool Available(XmlElement node) => featureEnabled(node.GetAttribute("feature")) && (hasLocale?.Invoke(node.GetAttribute("locale")) ?? true);

        var grades = new Dictionary<(AllianceType, int), FameTable.Grade>();
        foreach (XmlElement node in (fame?.SelectNodes("/ms2/fame")?.OfType<XmlElement>() ?? [])) {
            AllianceType alliance = ParseAlliance(node.GetAttribute("alliance"));
            int grade = ParseIntOrZero(node.GetAttribute("grade"));
            if (alliance == AllianceType.AnyFaction || grade <= 0 || !Available(node)) {
                continue;
            }
            grades[(alliance, grade)] = new FameTable.Grade(alliance, grade, ParseIntOrZero(node.GetAttribute("requirePoint")));
        }

        var logs = new Dictionary<int, FameTable.Log>();
        foreach (XmlElement node in (fameLog?.SelectNodes("/ms2/fame")?.OfType<XmlElement>() ?? [])) {
            AllianceType alliance = ParseAlliance(node.GetAttribute("alliance"));
            int id = ParseIntOrZero(node.GetAttribute("id"));
            if (alliance == AllianceType.AnyFaction || id <= 0 || !Available(node)) {
                continue;
            }
            logs[id] = new FameTable.Log(id, alliance, ParseIntOrZero(node.GetAttribute("grade")));
        }
        // LoadFameDef: each available season's requireQuest by its name (Parse_14021a480, commonenum.cpp:743); a later
        // season of the same name replaces the earlier one (SetAt).
        var seasons = new Dictionary<int, int>();
        foreach (XmlElement node in (fameDef.SelectNodes("/ms2/season")?.OfType<XmlElement>() ?? [])) {
            if (!Available(node)) {
                continue;
            }
            int season = node.GetAttribute("name").ToLowerInvariant() switch {
                "skyfotress" => 1,
                "kritiasexped" => 2,
                "georg" => 3,
                _ => 0,
            };
            seasons[season] = ParseIntOrZero(node.GetAttribute("requireQuest"));
        }
        return new FameTable(methods, officers,
            grades.Values.OrderBy(row => row.Alliance).ThenBy(row => row.Level).ToList(),
            logs.Values.OrderBy(row => row.Id).ToList(),
            seasons);

        static int ParseIntOrZero(string value) => string.IsNullOrWhiteSpace(value) ? 0 : int.Parse(value.Trim(), CultureInfo.InvariantCulture);
    }

    // The parser has no reader for this table, so the rows are read as XML, with the feature and locale filter
    // the other tables use. Rows keep the file's order (GetCurrentSeason takes the first row holding the time)
    // and the rewards are sorted highest requireScore first, as DungeonSeason::Load sorts them.
    private DungeonSeasonTable ParseDungeonSeason() {
        return new DungeonSeasonTable(ReadDungeonSeasons(xmlReader.GetXmlDocument(xmlReader.GetEntry("table/dungeonseason.xml"))));
    }

    public static List<DungeonSeasonTable.Entry> ReadDungeonSeasons(XmlDocument document, Func<XmlElement, bool>? available = null) {
        available ??= node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        var results = new List<DungeonSeasonTable.Entry>();
        XmlNodeList? nodes = document.SelectNodes("/ms2/DungeonSeason");
        if (nodes == null) {
            return results;
        }

        foreach (XmlElement node in nodes.OfType<XmlElement>()) {
            if (!available(node)) {
                continue;
            }

            DungeonSeasonTable.Reward[] rewards = node.SelectNodes("Reward")?.OfType<XmlElement>()
                .Select(reward => new DungeonSeasonTable.Reward(
                    RequireScore: ParseIntOr(reward.GetAttribute("requireScore")),
                    ItemId: ParseIntOr(reward.GetAttribute("itemID")),
                    Grade: ParseIntOr(reward.GetAttribute("grade")),
                    Count: Math.Max(1, ParseIntOr(reward.GetAttribute("count")))))
                .OrderByDescending(reward => reward.RequireScore)
                .ToArray() ?? [];
            results.Add(new DungeonSeasonTable.Entry(
                SeasonId: ParseIntOr(node.GetAttribute("seasonID")),
                StartTime: ParseTime(node.GetAttribute("startTime"), DateTime.MinValue),
                EndTime: ParseTime(node.GetAttribute("endTime"), DateTime.MaxValue),
                MaxSeasonScore: ParseIntOr(node.GetAttribute("maxSeasonScore")),
                SystemMailId: ParseIntOr(node.GetAttribute("systemMailID")),
                DayOfWeeks: ParseIntOr(node.GetAttribute("dayOfWeeks")),
                Rewards: rewards));
        }
        return results;

        static int ParseIntOr(string value) => string.IsNullOrWhiteSpace(value) ? 0 : int.Parse(value.Trim(), CultureInfo.InvariantCulture);
        static DateTime ParseTime(string value, DateTime fallback) =>
            DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd-HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time) ? time : fallback;
    }

    // The parser has no reader for this table, so the rows are read as XML. The rows are keyed by round; the
    // rows without a locale come first, and a later row for the same round (a locale's) replaces an earlier
    // one, with the feature and locale filter the other tables use. items holds the reward items as
    // id,rank,count (the order of ItemEntity's itemID, grade and count, which the result packet sends); the
    // shipped rows hold one item each, so more items are read as further triples in the same list.
    private ArcadeGameTable ParseArcadeGame() {
        ArcadeGameTable table = new ArcadeGameTable(ReadArcadeGames(xmlReader.GetXmlDocument(xmlReader.GetEntry("table/arcadegame.xml"))));
        Console.WriteLine($"arcadegame: {table.Entries.Count} games after the feature filter");
        return table;
    }

    // <arcadeGame id feature sortingOrder arcadeBanner targetField [isEventArcade]/>, filtered by feature and locale.
    public static Dictionary<int, ArcadeGameTable.Entry> ReadArcadeGames(XmlDocument document, Func<XmlElement, bool>? available = null) {
        available ??= node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        var results = new Dictionary<int, ArcadeGameTable.Entry>();
        foreach (XmlElement node in document.SelectNodes("/ms2/arcadeGame")!.OfType<XmlElement>()) {
            if (!available(node) || !int.TryParse(node.GetAttribute("id"), out int id)) {
                continue;
            }
            int.TryParse(node.GetAttribute("sortingOrder"), out int sortingOrder);
            int.TryParse(node.GetAttribute("targetField"), out int targetField);
            results[id] = new ArcadeGameTable.Entry(id, sortingOrder, targetField, node.GetAttribute("isEventArcade") == "1");
        }
        return results;
    }

    private DarkStreamTable ParseDarkStream() {
        return new DarkStreamTable(ReadDarkStreamRewards(xmlReader.GetXmlDocument(xmlReader.GetEntry("table/darkstream.xml"))));
    }

    public static Dictionary<int, DarkStreamTable.Entry> ReadDarkStreamRewards(XmlDocument document, Func<XmlElement, bool>? available = null) {
        available ??= node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        var results = new Dictionary<int, DarkStreamTable.Entry>();
        XmlNodeList? nodes = document.SelectNodes("/ms2/reward");
        if (nodes == null) {
            return results;
        }

        foreach (XmlElement node in nodes.OfType<XmlElement>()) {
            if (!available(node)) {
                continue;
            }

            int round = ParseIntOr(node.GetAttribute("round"));
            string expRate = node.GetAttribute("expRate");
            results[round] = new DarkStreamTable.Entry(
                Round: round,
                ExpRate: string.IsNullOrWhiteSpace(expRate) ? 0f : float.Parse(expRate.Trim(), CultureInfo.InvariantCulture),
                Meso: ParseIntOr(node.GetAttribute("meso")),
                Habi: ParseIntOr(node.GetAttribute("habi")),
                Items: ParseItems(node.GetAttribute("items")));
        }
        return results;

        static int ParseIntOr(string value) => string.IsNullOrWhiteSpace(value) ? 0 : int.Parse(value.Trim(), CultureInfo.InvariantCulture);

        static List<RewardItem> ParseItems(string value) {
            string[] parts = value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length % 3 != 0) {
                throw new FormatException($"Dark Stream reward items are not id,rank,count triples: {value}");
            }
            var items = new List<RewardItem>();
            for (int i = 0; i < parts.Length; i += 3) {
                items.Add(new RewardItem(
                    int.Parse(parts[i], CultureInfo.InvariantCulture),
                    short.Parse(parts[i + 1], CultureInfo.InvariantCulture),
                    int.Parse(parts[i + 2], CultureInfo.InvariantCulture)));
            }
            return items;
        }
    }

    // The parser has no reader for this table, so the rows are read as XML. The client skips the rows its
    // feature or locale filter refuses (IsElementAvailable) and keys the rest by requireItemLevel; a later
    // row with the same level replaces an earlier one (CExpTable::LoadPetEvolution).
    private PetEvolutionTable ParsePetEvolution() {
        return new PetEvolutionTable(ReadPetEvolutions(xmlReader.GetXmlDocument(xmlReader.GetEntry("table/petevolution.xml"))));
    }

    public static Dictionary<int, PetEvolutionTable.Entry> ReadPetEvolutions(XmlDocument document, Func<XmlElement, bool>? available = null) {
        available ??= node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        var results = new Dictionary<int, PetEvolutionTable.Entry>();
        XmlNodeList? nodes = document.SelectNodes("/ms2/petEvolution");
        if (nodes == null) {
            return results;
        }

        foreach (XmlElement node in nodes.OfType<XmlElement>()) {
            if (!available(node)) {
                continue;
            }

            int level = ParseIntOr(node.GetAttribute("requireItemLevel"));
            int[] grades = new int[4];
            for (int i = 0; i < grades.Length; i++) {
                grades[i] = ParseIntOr(node.GetAttribute($"Grade{i + 1}"));
            }
            results[level] = new PetEvolutionTable.Entry(level, grades);
        }
        return results;

        static int ParseIntOr(string value) => string.IsNullOrWhiteSpace(value) ? 0 : int.Parse(value.Trim(), CultureInfo.InvariantCulture);
    }

    // The parser has no reader for this table, so the rows are read as XML. The client skips the rows its
    // feature or locale filter refuses (IsElementAvailable) and the levels outside 1-99; a later row with the
    // same level replaces an earlier one (CExpTable::LoadPetExp).
    private PetExpTable ParsePetExp() {
        return new PetExpTable(ReadPetExps(xmlReader.GetXmlDocument(xmlReader.GetEntry("table/petexp.xml"))));
    }

    private static readonly string[] PetExpColumns = ["normal", "rare", "elite", "excellent", "legendary", "artifact"];

    public static Dictionary<int, long[]> ReadPetExps(XmlDocument document, Func<XmlElement, bool>? available = null) {
        available ??= node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        var results = new Dictionary<int, long[]>();
        XmlNodeList? nodes = document.SelectNodes("/ms2/exp");
        if (nodes == null) {
            return results;
        }

        foreach (XmlElement node in nodes.OfType<XmlElement>()) {
            if (!available(node)) {
                continue;
            }

            string levelText = node.GetAttribute("level");
            int level = string.IsNullOrWhiteSpace(levelText) ? 0 : int.Parse(levelText.Trim(), CultureInfo.InvariantCulture);
            if (level < 1 || level > 99) {
                continue;
            }

            var row = new long[PetExpColumns.Length];
            for (int i = 0; i < row.Length; i++) {
                string value = node.GetAttribute(PetExpColumns[i]);
                row[i] = string.IsNullOrWhiteSpace(value) ? 0 : long.Parse(value.Trim(), CultureInfo.InvariantCulture);
            }
            results[level] = row;
        }
        return results;
    }

    // The played client's table/itemenchanttransform.xml (else the data pack's), read as the client's loader reads it
    // (CItemEnchantTransformTable::LoadItemEnchantTransform, ClientTables.EnchantTransformTable). A row that stops the
    // client's load leaves the client with no table, so the server has none either; the ingest says which row it was.
    private ItemEnchantTransformTable ParseItemEnchantTransform() {
        ClientTables.EnchantTransformTable.Result read = ClientTables.EnchantTransformTable.Read(ClientTableFiles.Root(playedReader, xmlReader, ClientTableSource.ItemEnchantTransform), ClientTableFiles.RowPick());
        if (!read.Loaded) {
            Console.WriteLine($"{ClientTableSource.ItemEnchantTransform}: the client stops reading the table at transform row {read.FailedRow} (a rank, slot, item or first output of 0), so it has none; no transform is ingested.");
            return new ItemEnchantTransformTable([]);
        }
        return new ItemEnchantTransformTable(read.Rows.Select(row => new ItemEnchantTransformTable.Entry(
            Rarity: (int) row.InputRank,
            LimitLevel: (int) row.InputLimitLevel,
            EnchantLevel: (int) row.InputEnchantLevel,
            Slots: row.InputSlots.Select(slot => (int) slot).ToArray(),
            ItemIds: row.InputItemIds.Select(id => (int) id).ToArray(),
            NeedMeso: row.NeedMeso,
            Outputs: row.Outputs.Select(output => new ItemEnchantTransformTable.Output(
                ItemId: (int) output.Id,
                Rarity: (int) output.Rank,
                Amount: (int) output.Count)).ToArray())).ToList());
    }

    private JobTable ParseJobTable() {
        var results = new Dictionary<JobCode, JobTable.Entry>();
        Maple2.File.IO.Crypto.Common.PackFileEntry? playedJobs = playedReader?.Files.FirstOrDefault(file => file.Name == "table/job.xml");
        Dictionary<int, Dictionary<int, int[]>> playedSubs = playedJobs == null ? []
            : JobSubSkills.Played(playedReader!.GetXmlDocument(playedJobs), ClientListedRows.Available);
        int added = 0;
        foreach (Parser.Xml.Table.JobTable data in parser.ParseJobTable()) {
            HashSet<int> taken = JobSubSkills.Taken(data.skills.skill.Select(skill => (skill.main, skill.sub)));
            Dictionary<int, int[]>? jobSubs = playedSubs.GetValueOrDefault(data.code);
            int[] Sub(int main, int[] pack) {
                int[] sub = JobSubSkills.Merge(pack, jobSubs?.GetValueOrDefault(main), taken);
                added += sub.Length - pack.Length;
                return sub;
            }
            var skills = new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = data.skills.skill
                    .Where(skill => skill.subJobCode <= data.code) // This is not actually correct, but works.
                    .Select(skill => new JobTable.Skill(skill.main, Sub(skill.main, skill.sub), skill.maxLevel, skill.quickSlotPriority))
                    .ToArray(),
                [SkillRank.Awakening] = data.skills.skill
                    .Where(skill => skill.subJobCode > data.code) // This is not actually correct, but works.
                    .Select(skill => new JobTable.Skill(skill.main, Sub(skill.main, skill.sub), skill.maxLevel, skill.quickSlotPriority))
                    .ToArray(),
            };

            results[(JobCode) data.code] = new JobTable.Entry(Tutorial: new JobTable.Tutorial(StartField: data.startField,
                    SkipField: data.tutorialSkipField.Length > 0 ? data.tutorialSkipField[0] : 0,
                    SkipItem: data.tutorialSkipItem,
                    OpenMaps: data.tutorialClearOpenMaps,
                    OpenTaxis: data.tutorialClearOpenTaxis,
                    StartItem: data.startInvenItem.item.Select(item => new JobTable.Item(item.itemID, item.grade, item.count)).ToArray(),
                    Reward: data.reward.item.Select(item => new JobTable.Item(item.itemID, item.grade, 1)).ToArray()),
                Skills: skills,
                BaseSkills: data.learn.SelectMany(learn => learn.skill)
                    .SelectMany(skill => skill.sub.Append(skill.id))
                    .OrderBy(id => id)
                    .ToArray());
        }

        Console.WriteLine($"Job table sub skills only the played client's job.xml has, added: {added}");
        return new JobTable(results);
    }

    // The client reads its own table/magicpath.xml (CMagicData::LoadMagicPath, client/ms2/magicdata.cpp:307; a listed id
    // twice keeps the last). Under LOCALE over another region's pack, the played client's paths are read over the pack's:
    // a path only the client has is added (projectile and summon moves its skills name), a path both have takes the
    // client's moves, and a path only the pack has stays.
    private MagicPathTable ParseMagicPath() {
        XmlDocument? client = ClientListedRows.PlayedTableForLocale(playedReader, "magicpath.xml", Maple2.File.Parser.Tools.Sanitizer.SanitizeMagicPath);
        MagicPathTable table = MagicPaths(xmlReader.GetString(xmlReader.GetEntry("table/magicpath.xml")), client, PackTables.Locale, out ClientListedRows.Counts? counts);
        ReportClientListed("magicpath.xml", counts);
        return table;
    }

    public static MagicPathTable MagicPaths(string packXml, XmlDocument? client, string packLocale, out ClientListedRows.Counts? counts) {
        Maple2.File.Parser.Xml.Table.MagicPath root = ClientListedRows.Read<Maple2.File.Parser.Xml.Table.MagicPath>(packXml, client, "type", "id",
            Maple2.File.Parser.Tools.Sanitizer.SanitizeMagicPath, packLocale, out counts);
        var results = new Dictionary<long, IReadOnlyList<MagicPath>>();
        foreach (MagicType type in root.type) {
            long id = type.id;
            // An id listed twice (60073021, 50000303, 5009, 5101): the last row stays, as in the client (magicdata.cpp:302).
            List<MagicPath> moves = type.move.Select(move => new MagicPath(
                Align: move.align,
                AlignHeight: move.alignCubeHeight,
                Rotate: move.rotation,
                IgnoreAdjust: move.ignoreAdjustCubePosition,
                ExplosionByDestroy: move.explosionByDestroy,
                CatmullRom: move.catmullrom != 0,
                IgnorePhysXTestInitPosition: move.ignorePhysxTestInitPosition,
                IgnoreCancelAtSpawnTime: move.ignoreCancelAtSpawnTime,
                Direction: move.direction != default ? Vector3.Normalize(move.direction) : default,
                FireOffset: move.fireOffsetPosition,
                FireFixed: move.fireFixedPosition,
                ControlValue0: move.controlValue0,
                ControlValue1: move.controlValue1,
                ControlEndOffsetValue: move.controlEndOffsetValue,
                TraceTargetOffset: move.traceTargetOffsetPos,
                TraceTargetDuration: move.traceTargetDuration,
                Velocity: move.vel,
                Distance: move.distance,
                RotateZDegree: move.dirRotZDegree,
                LifeTime: move.lifeTime,
                DelayTime: move.delayTime,
                SpawnTime: move.spawnTime,
                DestroyTime: move.destroyTime,
                ControlRate: move.controlRate,
                LookAtType: move.lookAtType,
                PiercingAttackInterval: move.piercingAttackInterval,
                PiercingAttackMaxTargetCount: move.piercingAttackMaxTargetCount,
                NonTargetMoveDistance: move.nonTargetMoveDistance,
                MoveEndHoldDuration: move.moveEndHoldDuration
            )).ToList();
            results[id] = moves;
        }

        return new MagicPathTable(results);
    }

    private InstrumentTable ParseInstrument() {
        var categories = new Dictionary<int, (int MidiId, int PercussionId)>();
        foreach ((int _, InstrumentCategoryInfo info) in parser.ParseInstrumentCategoryInfo()) {
            categories[info.id] = (info.GMId, info.percussionId);
        }

        var results = new Dictionary<int, InstrumentMetadata>();
        if (playedReader != null) {
            return PlayedInstruments(categories);
        }
        foreach ((int id, InstrumentInfo info) in parser.ParseInstrumentInfo()) {
            if (!categories.ContainsKey(info.category)) {
                Console.WriteLine($"Instrument {id} does not have a matching category: {info.category}");
                continue;
            }

            (int midiId, int percussionId) = categories[info.category];
            results[id] = new InstrumentMetadata(
                Id: info.id,
                EquipId: info.equipItemId,
                ScoreCount: info.soloRelayScoreCount,
                Category: info.category,
                MidiId: midiId,
                PercussionId: percussionId);
        }

        return new InstrumentTable(results);
    }

    // With a played client the instruments and their categories are its tables' (ClientTableRows.Instruments and
    // InstrumentCategories): the instruments it can play and the MIDI program and percussion set it plays each with.
    // LoadInstruments keeps an instrument whose category has no row (the category is looked up only when it plays), so
    // it is kept here with MIDI program and percussion set 0 and counted (the server reads only its category and the
    // percussion set, 0 when there is none). The pack's read, unchanged, leaves such a row out.
    private InstrumentTable PlayedInstruments(Dictionary<int, (int MidiId, int PercussionId)> packCategories) {
        ClientTables.RowPick pick = ClientTableFiles.RowPick();
        Dictionary<int, ClientTableRows.InstrumentCategory> categories =
            ClientTableRows.InstrumentCategories(ClientTableFiles.Root(playedReader, xmlReader, ClientTableRows.InstrumentCategoryFile), pick);
        Console.WriteLine(ClientTableRows.Compare<(int MidiId, int PercussionId)>(categories.ToDictionary(entry => entry.Key, entry => (entry.Value.GMId, entry.Value.PercussionId)),
                packCategories, ("GMId", entry => entry.MidiId), ("percussionId", entry => entry.PercussionId))
            .Line("instrumentcategoryinfo"));

        var pack = new Dictionary<int, InstrumentMetadata>();
        foreach ((int id, InstrumentInfo info) in parser.ParseInstrumentInfo()) {
            if (packCategories.TryGetValue(info.category, out (int MidiId, int PercussionId) category)) {
                pack[id] = new InstrumentMetadata(info.id, info.equipItemId, info.soloRelayScoreCount, info.category, category.MidiId, category.PercussionId);
            }
        }

        Dictionary<int, InstrumentMetadata> results = ClientTableRows.InstrumentEntries(
            ClientTableRows.Instruments(ClientTableFiles.Root(playedReader, xmlReader, ClientTableRows.InstrumentFile), pick), categories, out int noCategory);
        Console.WriteLine(ClientTableRows.Compare(results, pack, ("equipItemId", entry => entry.EquipId),
                ("soloRelayScoreCount", entry => entry.ScoreCount), ("category", entry => entry.Category),
                ("GMId", entry => entry.MidiId), ("percussionId", entry => entry.PercussionId))
            .Line("instrumentinfo") + $"; {noCategory} rows with no category row (kept, MIDI program and percussion 0)");
        return new InstrumentTable(results);
    }

    private InteractObjectTable ParseInteractObject() {
        var results = new Dictionary<int, InteractObjectMetadata>();
        results = MergeInteractObjectTable(results, parser.ParseInteractObjectMastery(), new Dictionary<int, int>());
        XmlDocument objects = tables.WithMissing("interactobject.xml", Maple2.File.Parser.Tools.Sanitizer.RemoveEmpty);
        results = MergeInteractObjectTable(results, PlayedTables.Deserialize<InteractObjectRoot>(objects).interact.Select(info => (info.id, info)),
            ReadInteractObjectLevels(objects));
        return new InteractObjectTable(results);
    }

    // <interact id><drop objectLevel> as the client reads it (InteractRules.ObjectLevel), by id, a later row replacing an
    // earlier one. Read from the XML: the parser keeps only the levels its enum names and loses 48 (13000010-13000014).
    public static Dictionary<int, int> ReadInteractObjectLevels(XmlDocument document, Func<XmlElement, bool>? available = null) {
        available ??= node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        var results = new Dictionary<int, int>();
        foreach (XmlElement node in document.SelectNodes("/ms2/interact")!.OfType<XmlElement>()) {
            if (!available(node) || !int.TryParse(node.GetAttribute("id"), out int id)) {
                continue;
            }
            results[id] = InteractRules.ObjectLevel((node.SelectSingleNode("drop") as XmlElement)?.GetAttribute("objectLevel"));
        }
        return results;
    }

    // <reward>, null when it gives nothing. The parser's exp types are named as ours.
    private static InteractObjectMetadataReward? InteractReward(InteractObject.Reward? reward) {
        if (reward == null) {
            return null;
        }
        var result = new InteractObjectMetadataReward(reward.exp, ToModelExpType(reward.firstExpType), reward.firstRelativeExpRate,
            ToModelExpType(reward.expType), reward.relativeExpRate);
        return result.Exp != 0 || InteractRules.ExpValid(result.FirstExpType, result.FirstRate) || InteractRules.ExpValid(result.ExpType, result.Rate)
            ? result : null;

        static Maple2.Model.Enum.ExpType ToModelExpType(Maple2.File.Parser.Enum.ExpType type) =>
            System.Enum.TryParse(type.ToString(), out Maple2.Model.Enum.ExpType value) ? value : Maple2.Model.Enum.ExpType.none;
    }

    private Dictionary<int, InteractObjectMetadata> MergeInteractObjectTable(Dictionary<int, InteractObjectMetadata> results, IEnumerable<(int Id, InteractObject Info)> parser,
                                                                            IReadOnlyDictionary<int, int> objectLevels) {
        foreach ((int id, InteractObject info) in parser) {
            var spawn = new InteractObjectMetadataSpawn[info.spawn.code.Length];
            for (int i = 0; i < spawn.Length; i++) {
                spawn[i] = new InteractObjectMetadataSpawn(
                    Id: info.spawn.code[i],
                    Radius: info.spawn.radius[i],
                    Count: info.spawn.count[i],
                    Probability: info.spawn.prop[i],
                    LifeTime: info.spawn.lifeTime[i]);
            }

            results[id] = new InteractObjectMetadata(
                Id: info.id,
                Type: (InteractType) info.type,
                Collection: info.collection,
                ReactCount: info.reactCount,
                TargetPortalId: info.portal.targetPortalId,
                GuildPosterId: info.guild.housePosterId,
                WeaponItemId: info.weapon.weaponItemId,
                Item: new InteractObjectMetadataItem(info.item.code, info.item.consume, info.item.rank, info.item.checkCount, info.gathering.receipeID),
                Time: new InteractObjectMetadataTime(info.time.resetTime, info.time.reactTime, info.time.hideTime),
                Drop: new InteractObjectMetadataDrop(info.drop.objectDropRank, info.drop.globalDropBoxId ?? [], info.drop.individualDropBoxId ?? [], info.drop.dropHeight, info.drop.dropDistance,
                    ObjectLevel: objectLevels.GetValueOrDefault(id)),
                AdditionalEffect: new InteractObjectMetadataEffect(
                    Condition: ParseConditional(info.conditionAdditionalEffect),
                    Invoke: ParseInvoke(info.additionalEffect),
                    ModifyCode: info.additionalEffect.modify.code,
                    ModifyTime: info.additionalEffect.modify.modifyTime),
                Spawn: spawn,
                Ui: string.IsNullOrEmpty(info.ui?.swf) ? null : new InteractObjectMetadataUi(info.ui.swf, info.ui.value ?? ""),
                InteractionDistance: info.validate?.interactionDistance ?? 0,
                WebOpen: string.IsNullOrEmpty(info.webOpen?.url) ? null : new InteractObjectMetadataWebOpen((byte) info.webOpen.type, info.webOpen.url),
                Gates: new InteractObjectMetadataGates(
                    HomePrivilege: info.homePrivilege?.check is > 0,
                    ArenaTeam: info.arena?.canInteractTeamId ?? 0,
                    Quest: InteractQuestMask(info.quest),
                    MasteryType: (MasteryType) (info.mastery?.type ?? 0),
                    MasteryGrade: info.mastery?.value ?? 0,
                    FieldId: info.validate?.fieldID ?? 0),
                Reward: InteractReward(info.reward)
            );
        }
        return results;

        // <quest maskQuestID="a,b|..." maskQuestState="c,d|...">: one range per "|" part, start quest a in mode c and end
        // quest b in mode d (ParseQuestMask @0x140764310, FUN_140764760). Lists of different lengths give no range
        // at all, a part whose two lists differ gives none; the mask shows (QuestMask's m_result 1). A mask without a
        // valid range (QuestMaskRules.Valid) gates nothing and is left out.
        static QuestMaskNpcTable.Mask? InteractQuestMask(InteractObject.Quest? quest) {
            if (quest == null || quest.maskQuestID.Length != quest.maskQuestState.Length) {
                return null;
            }
            var ranges = new List<QuestMaskNpcTable.Range>();
            for (int i = 0; i < quest.maskQuestID.Length; i++) {
                int[] ids = Ints(quest.maskQuestID[i]);
                int[] states = Ints(quest.maskQuestState[i]);
                if (ids.Length != states.Length) {
                    continue;
                }
                ranges.Add(new QuestMaskNpcTable.Range(ids.ElementAtOrDefault(0), states.ElementAtOrDefault(0),
                    ids.ElementAtOrDefault(1), states.ElementAtOrDefault(1)));
            }
            var mask = new QuestMaskNpcTable.Mask(true, ranges);
            return QuestMaskRules.Valid(mask) ? mask : null;

            static int[] Ints(string text) {
                return text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(part => int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0).ToArray();
            }
        }

        InteractObjectMetadataEffect.ConditionEffect[] ParseConditional(InteractObject.ConditionAdditionalEffect additionalEffect) {
            if (additionalEffect.id.Length == 0 || additionalEffect.id[0] == 0) {
                return [];
            }

            return additionalEffect.id.Zip(additionalEffect.level, (effectId, level) =>
                new InteractObjectMetadataEffect.ConditionEffect(effectId, level)).ToArray();
        }

        InteractObjectMetadataEffect.InvokeEffect[] ParseInvoke(InteractObject.AdditionalEffect additionalEffect) {
            if (additionalEffect.invoke.code.Length == 0 || additionalEffect.invoke.code[0] == 0) {
                return [];
            }

            return additionalEffect.invoke.code
                .Zip(additionalEffect.invoke.level, (effectId, level) => new { skillId = effectId, level })
                .Zip(additionalEffect.invoke.prop, (effect, prop) =>
                    new InteractObjectMetadataEffect.InvokeEffect(effect.skillId, effect.level, prop))
                .ToArray();
        }
    }

    private ItemOptionConstantTable ParseItemOptionConstant() {
        var results = new Dictionary<int, IReadOnlyDictionary<int, ItemOptionConstant>>();
        foreach (ItemOptionConstantData entry in optionParser.ParseConstant()) {
            var statValues = new Dictionary<BasicAttribute, int>();
            var statRates = new Dictionary<BasicAttribute, float>();
            foreach (BasicAttribute attribute in Enum.GetValues<BasicAttribute>()) {
                int value = entry.StatValue((byte) attribute);
                if (value != default) {
                    statValues[attribute] = value;
                }
                float rate = entry.StatRate((byte) attribute);
                if (rate != default) {
                    statRates[attribute] = rate;
                }
            }

            var specialValues = new Dictionary<SpecialAttribute, int>();
            var specialRates = new Dictionary<SpecialAttribute, float>();
            foreach (SpecialAttribute attribute in Enum.GetValues<SpecialAttribute>()) {
                byte index = attribute.OptionIndex();
                if (index == byte.MaxValue) continue;

                SpecialAttribute fixAttribute = attribute.SgiTarget(entry.sgi_target);
                int value = entry.SpecialValue(index);
                if (value != default) {
                    specialValues[fixAttribute] = value;
                }
                float rate = entry.SpecialRate(index);
                if (rate != default) {
                    specialRates[fixAttribute] = rate;
                }
            }

            if (!results.ContainsKey(entry.code)) {
                results[entry.code] = new Dictionary<int, ItemOptionConstant>();
            }

            var option = new ItemOptionConstant(
                Values: statValues,
                Rates: statRates,
                SpecialValues: specialValues,
                SpecialRates: specialRates);
            (results[entry.code] as Dictionary<int, ItemOptionConstant>)!.Add(entry.grade, option);
        }

        return new ItemOptionConstantTable(results);
    }

    private ItemOptionRandomTable ParseItemOptionRandom() {
        return new ItemOptionRandomTable(optionParser.ParseRandom().ToDictionary());
    }

    private ItemOptionStaticTable ParseItemOptionStatic() {
        return new ItemOptionStaticTable(optionParser.ParseStatic().ToDictionary());
    }

    private ItemOptionPickTable ParseItemOptionPick() {
        var results = new Dictionary<int, IReadOnlyDictionary<int, ItemOptionPickTable.Option>>();
        foreach (ItemOptionPick entry in optionParser.ParsePick()) {
            var constantValue = new Dictionary<BasicAttribute, int>();
            for (int i = 0; i < entry.constant_value.Length; i += 2) {
                if (string.IsNullOrWhiteSpace(entry.constant_value[i])) continue;
                constantValue.Add(entry.constant_value[i].ToBasicAttribute(), int.Parse(entry.constant_value[i + 1]));
            }
            var constantRate = new Dictionary<BasicAttribute, int>();
            for (int i = 0; i < entry.constant_rate.Length; i += 2) {
                if (string.IsNullOrWhiteSpace(entry.constant_rate[i])) continue;
                constantRate.Add(entry.constant_rate[i].ToBasicAttribute(), int.Parse(entry.constant_rate[i + 1]));
            }
            var staticValue = new Dictionary<BasicAttribute, int>();
            for (int i = 0; i < entry.static_value.Length; i += 2) {
                if (string.IsNullOrWhiteSpace(entry.static_value[i])) continue;
                staticValue.Add(entry.static_value[i].ToBasicAttribute(), int.Parse(entry.static_value[i + 1]));
            }
            var staticRate = new Dictionary<BasicAttribute, int>();
            for (int i = 0; i < entry.static_rate.Length; i += 2) {
                if (string.IsNullOrWhiteSpace(entry.static_rate[i])) continue;
                staticRate.Add(entry.static_rate[i].ToBasicAttribute(), int.Parse(entry.static_rate[i + 1]));
            }
            var randomValue = new Dictionary<BasicAttribute, int>();
            for (int i = 0; i < entry.random_value.Length; i += 2) {
                if (string.IsNullOrWhiteSpace(entry.random_value[i])) continue;
                randomValue.Add(entry.random_value[i].ToBasicAttribute(), int.Parse(entry.random_value[i + 1]));
            }
            var randomRate = new Dictionary<BasicAttribute, int>();
            for (int i = 0; i < entry.random_rate.Length; i += 2) {
                if (string.IsNullOrWhiteSpace(entry.random_rate[i])) continue;
                randomRate.Add(entry.random_rate[i].ToBasicAttribute(), int.Parse(entry.random_rate[i + 1]));
            }

            if (!results.ContainsKey(entry.optionPickID)) {
                results[entry.optionPickID] = new Dictionary<int, ItemOptionPickTable.Option>();
            }

            var option = new ItemOptionPickTable.Option(constantValue, constantRate, staticValue, staticRate, randomValue, randomRate);
            (results[entry.optionPickID] as Dictionary<int, ItemOptionPickTable.Option>)!.Add(entry.itemGrade, option);
        }
        return new ItemOptionPickTable(results);
    }

    private ItemVariationTable ParseItemVariation() {
        var values = new Dictionary<BasicAttribute, List<ItemVariationTable.Range<int>>>();
        var rates = new Dictionary<BasicAttribute, List<ItemVariationTable.Range<float>>>();
        var specialValues = new Dictionary<SpecialAttribute, List<ItemVariationTable.Range<int>>>();
        var specialRates = new Dictionary<SpecialAttribute, List<ItemVariationTable.Range<float>>>();
        var unknownOptions = new List<string>();
        foreach (ItemOptionVariation.Option option in optionParser.ParseVariation()) {
            string name = option.OptionName;
            if (name.StartsWith("sid")) { // Don't know what stat this maps to.
                unknownOptions.Add(name);
                continue;
            }

            if (option.OptionValueVariation != 0) {
                var variation = new ItemVariationTable.Range<int>(
                    Min: option.OptionValueMin,
                    Max: option.OptionValueMax,
                    Variation: option.OptionValueVariation);
                try {
                    if (values.ContainsKey(name.ToBasicAttribute())) {
                        values[name.ToBasicAttribute()].Add(variation);
                    } else {
                        values.Add(name.ToBasicAttribute(), [variation]);
                    }
                } catch (ArgumentOutOfRangeException) {
                    if (specialValues.ContainsKey(name.ToSpecialAttribute())) {
                        specialValues[name.ToSpecialAttribute()].Add(variation);
                    } else {
                        specialValues.Add(name.ToSpecialAttribute(), [variation]);
                    }
                }
            } else if (option.OptionRateVariation != 0) {
                if (name.EndsWith("_rate")) {
                    name = name[..^"_rate".Length]; // sanitize suffix
                }

                var variation = new ItemVariationTable.Range<float>(
                    Min: option.OptionRateMin,
                    Max: option.OptionRateMax,
                    Variation: option.OptionRateVariation);
                try {
                    if (rates.ContainsKey(name.ToBasicAttribute())) {
                        rates[name.ToBasicAttribute()].Add(variation);
                    } else {
                        rates.Add(name.ToBasicAttribute(), [variation]);
                    }
                } catch (ArgumentOutOfRangeException) {
                    if (specialRates.ContainsKey(name.ToSpecialAttribute())) {
                        specialRates[name.ToSpecialAttribute()].Add(variation);
                    } else {
                        specialRates.Add(name.ToSpecialAttribute(), [variation]);
                    }
                }
            }
        }

        DroppedRows.Log("itemoptionvariation.xml", "options left out, of no known stat", unknownOptions);

        Dictionary<BasicAttribute, ItemVariationTable.Range<int>[]> valuesArray = values.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray());
        Dictionary<BasicAttribute, ItemVariationTable.Range<float>[]> ratesArray = rates.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray());
        Dictionary<SpecialAttribute, ItemVariationTable.Range<int>[]> specialValuesArray = specialValues.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray());
        Dictionary<SpecialAttribute, ItemVariationTable.Range<float>[]> specialRatesArray = specialRates.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray());

        return new ItemVariationTable(valuesArray, ratesArray, specialValuesArray, specialRatesArray);
    }

    private IEnumerable<(string Type, ItemEquipVariationTable Table)> ParseItemEquipVariation() {
        foreach ((string type, List<ItemOptionVariationEquip.Option> options) in optionParser.ParseVariationEquip()) {
            var values = new Dictionary<BasicAttribute, ItemEquipVariationTable.Set<int>[]>();
            var rates = new Dictionary<BasicAttribute, ItemEquipVariationTable.Set<float>[]>();
            var specialValues = new Dictionary<SpecialAttribute, ItemEquipVariationTable.Set<int>[]>();
            var specialRates = new Dictionary<SpecialAttribute, ItemEquipVariationTable.Set<float>[]>();
            foreach (ItemOptionVariationEquip.Option option in options) {
                string name = option.name.ToLower();
                if (name.EndsWith("value")) {
                    var entries = new ItemEquipVariationTable.Set<int>[18];
                    for (int i = 0; i < 18; i++) {
                        entries[i] = new ItemEquipVariationTable.Set<int>(
                            Value: (int) option[i],
                            Weight: 1); // TODO: Weight
                    }

                    name = name[..^"value".Length]; // Remove suffix
                    try {
                        values.Add(name.ToBasicAttribute(), entries);
                    } catch (ArgumentOutOfRangeException) {
                        specialValues.Add(name.ToSpecialAttribute(), entries);
                    }

                } else if (name.EndsWith("rate")) {
                    var entries = new ItemEquipVariationTable.Set<float>[18];
                    for (int i = 0; i < 18; i++) {
                        entries[i] = new ItemEquipVariationTable.Set<float>(
                            Value: option[i],
                            Weight: 1); // TODO: Weight
                    }

                    name = name[..^"rate".Length]; // Remove suffix
                    try {
                        rates.Add(name.ToBasicAttribute(), entries);
                    } catch (ArgumentOutOfRangeException) {
                        specialRates.Add(name.ToSpecialAttribute(), entries);
                    }
                } else {
                    throw new ArgumentException($"Invalid option name: {option.name}");
                }
            }

            yield return (type, new ItemEquipVariationTable(values, rates, specialValues, specialRates));
        }
    }

    // The played client's set table (ClientSetItems: the bonus parts inside each set row) when there is one, else the
    // data pack's sets with the parts of their setitemoption.xml rows.
    private SetItemTable ParseSetItem() {
        SetItemTable pack = ParsePackSetItem();
        SetItemTable? client = ClientSetItems.Read(playedReader, language, out ClientSetItems.Counts? counts);
        if (client == null || counts == null) {
            Console.WriteLine($"{TableNames.SET_ITEM}: {pack.Entries.Count} sets (the data pack's), {pack.Entries.Values.Count(entry => entry.Options.Length > 0)} with parts, "
                + $"{pack.Entries.Values.Sum(entry => entry.Options.Length)} parts");
            return pack;
        }
        int added = 0, partsChanged = 0, itemsChanged = 0, partsRemoved = 0;
        foreach (SetItemTable.Entry entry in client.Entries.Values) {
            if (!pack.Entries.TryGetValue(entry.Info.Id, out SetItemTable.Entry? packEntry)) {
                added++;
                continue;
            }
            if (!entry.Info.ItemIds.SequenceEqual(packEntry.Info.ItemIds)) itemsChanged++;
            if (!SetBonusesEqual(entry.Options, packEntry.Options)) {
                partsChanged++;
                if (entry.Options.Length == 0) partsRemoved++;
            }
        }
        int packOnly = pack.Entries.Keys.Count(id => !client.Entries.ContainsKey(id));
        Console.WriteLine($"{TableNames.SET_ITEM}: {client.Entries.Count} sets (the played client's setiteminfo.xml), {counts.SetsWithParts} with parts, "
            + $"{counts.Parts} parts (stats {counts.Stats}, special abilities {counts.Specials}, effects {counts.Effects}, unmapped {counts.Unmapped}); "
            + $"against the data pack's {pack.Entries.Count}: {added} added, {packOnly} pack-only left out, {itemsChanged} other item ids, "
            + $"{partsChanged} other parts ({partsRemoved} without parts in the client)"
            + (counts.Unread.Count > 0 ? $"; part attributes the client does not read: {string.Join(", ", counts.Unread.Select(entry => $"{entry.Key} {entry.Value}"))}" : string.Empty)
            + (counts.StoppedAt != null ? $"; the client stops reading at {counts.StoppedAt}" : string.Empty));
        return client;
    }

    // The same parts with the same counts, effects and stats.
    internal static bool SetBonusesEqual(SetBonusMetadata[] a, SetBonusMetadata[] b) {
        static bool Same<TKey, TValue>(IReadOnlyDictionary<TKey, TValue> x, IReadOnlyDictionary<TKey, TValue> y) where TKey : notnull =>
            x.Count == y.Count && x.All(entry => y.TryGetValue(entry.Key, out TValue? value) && EqualityComparer<TValue>.Default.Equals(entry.Value, value));
        Dictionary<int, SetBonusMetadata> byCount = b.ToDictionary(part => part.Count);
        return a.Length == b.Length && a.All(part => byCount.TryGetValue(part.Count, out SetBonusMetadata? other)
            && part.AdditionalEffects.Where(effect => effect.Id != 0).SequenceEqual(other.AdditionalEffects.Where(effect => effect.Id != 0))
            && Same(part.Values, other.Values) && Same(part.Rates, other.Rates)
            && Same(part.SpecialValues, other.SpecialValues) && Same(part.SpecialRates, other.SpecialRates));
    }

    private SetItemTable ParsePackSetItem() {
        var options = new Dictionary<int, SetBonusMetadata[]>();
        foreach ((int id, SetItemOption option) in parser.ParseSetItemOption()) {
            var parts = new List<SetBonusMetadata>();
            foreach (SetItemOption.Part part in option.part) {
                var values = new Dictionary<BasicAttribute, long>();
                var rates = new Dictionary<BasicAttribute, float>();
                var specialValues = new Dictionary<SpecialAttribute, float>();
                var specialRates = new Dictionary<SpecialAttribute, float>();

                foreach (BasicAttribute attribute in Enum.GetValues<BasicAttribute>()) {
                    values.AddIfNotDefault(attribute, part.StatValue((byte) attribute));
                    rates.AddIfNotDefault(attribute, part.StatRate((byte) attribute));
                }

                // Since 4 is already "Boss" we can ignore sgi_boss_target
                Debug.Assert(part.sgi_boss_target is 0 or 4);
                foreach (SpecialAttribute attribute in Enum.GetValues<SpecialAttribute>()) {
                    byte attributeOption = attribute.OptionIndex();

                    if (attributeOption != byte.MaxValue) {
                        SpecialAttribute fixAttribute = attribute.SgiTarget(part.sgi_target);
                        specialValues.AddIfNotDefault(fixAttribute, part.SpecialValue(attributeOption));
                        specialRates.AddIfNotDefault(fixAttribute, part.SpecialRate(attributeOption));
                    }
                }

                parts.Add(new SetBonusMetadata(
                    Count: part.count,
                    AdditionalEffects: part.additionalEffectID.Zip(part.additionalEffectLevel,
                        (skillId, level) => new SetBonusAdditionalEffect(skillId, level)).ToArray(),
                    Values: values,
                    Rates: rates,
                    SpecialValues: specialValues,
                    SpecialRates: specialRates));
            }

            options[id] = parts.ToArray();
        }

        var results = new Dictionary<int, SetItemTable.Entry>();
        foreach ((int id, string name, SetItemInfo info) in parser.ParseSetItemInfo()) {
            Debug.Assert(options.ContainsKey(info.optionID));

            results[id] = new SetItemTable.Entry(
                Info: new SetItemInfoMetadata(
                    Id: id,
                    Name: name,
                    ItemIds: info.itemIDs,
                    OptionId: info.optionID),
                Options: options[info.optionID]);
        }

        return new SetItemTable(results);
    }

    // What an upgrade costs is what the client's window shows, from its own table (CItemLapenshardData's loader,
    // itemlapensharddata.cpp:245-272): the KR client asks for chaos onyx and onyx beside the crystals, the NA pack's rows
    // for the crystals only.
    private LapenshardUpgradeTable ParseLapenshardUpgradeTable() {
        var results = new Dictionary<int, LapenshardUpgradeTable.Entry>();
        foreach ((int itemId, ItemLapenshardUpgrade upgrade) in tables.Parser("itemlapenshardupgrade.xml").ParseItemLapenshardUpgrade()) {
            var ingredients = new List<LapenshardUpgradeTable.Ingredient>();
            if (upgrade.IngredientCount1 > 0 && upgrade.IngredientItemID1?.Length > 1) {
                ingredients.Add(new LapenshardUpgradeTable.Ingredient(Enum.Parse<ItemTag>(upgrade.IngredientItemID1[1]), upgrade.IngredientCount1));
            }
            if (upgrade.IngredientCount2 > 0 && upgrade.IngredientItemID2?.Length > 1) {
                ingredients.Add(new LapenshardUpgradeTable.Ingredient(Enum.Parse<ItemTag>(upgrade.IngredientItemID2[1]), upgrade.IngredientCount2));
            }
            if (upgrade.IngredientCount3 > 0 && upgrade.IngredientItemID3?.Length > 1) {
                ingredients.Add(new LapenshardUpgradeTable.Ingredient(Enum.Parse<ItemTag>(upgrade.IngredientItemID3[1]), upgrade.IngredientCount3));
            }

            results.Add(itemId, new LapenshardUpgradeTable.Entry(
                Level: upgrade.LapenLevel,
                GroupId: upgrade.LapenGroupID,
                NextItemId: upgrade.NextItemID,
                RequireCount: upgrade.GroupLapenshardMinCount,
                Ingredients: ingredients,
                Meso: upgrade.meso));
        }

        return new LapenshardUpgradeTable(results);
    }

    internal ItemSocketTable ParseItemSocketTable() {
        var results = new Dictionary<int, IReadOnlyDictionary<int, ItemSocketMetadata>>();
        IEnumerable<IGrouping<int, ItemSocket>> groups = tables.Parser("itemsocket.xml").ParseItemSocket()
            .Select(entry => entry.Socket)
            .GroupBy(entry => entry.id);
        foreach (IGrouping<int, ItemSocket> group in groups) {
            var idResults = new Dictionary<int, ItemSocketMetadata>();
            foreach (ItemSocket socket in group) {
                idResults.Add(socket.grade, new ItemSocketMetadata(
                    MaxCount: socket.maxCount,
                    OpenCount: socket.fixOpenCount,
                    OpenType: socket.openType));
            }
            results.Add(group.Key, idResults);
        }

        return new ItemSocketTable(results,
            SocketSystem: FeatureLocaleFilter.FeatureEnabled("ItemSocketSystem"),
            SocketTransfer: FeatureLocaleFilter.FeatureEnabled("ItemSocketTransfer01"));
    }

    // The client keys its recipes by id from its table/masteryreceipe.xml, the rows its feature and locale filter keeps,
    // a later row of an id replacing an earlier one (CMasteryTable::LoadReceipes, masterytable.cpp:226). With a played
    // client the recipes are that table's (ClientTableRows.MasteryRecipes): the KR Live client lists 11 recipes the data
    // folder's pack has no row for (SkinSocket, ItemMerge and DustExchangeScroll01 rows of smithing and alchemy), higher
    // gathering rate counts on 31 breeding and farming rows, and no row for 35 recipes only the pack lists, which its
    // mastery windows never show and the server no longer crafts.
    private MasteryRecipeTable ParseMasteryRecipe() {
        IEnumerable<(int, MasteryRecipe)> recipes = parser.ParseMasteryRecipe();
        if (playedReader != null) {
            Dictionary<int, MasteryRecipeTable.Entry> pack = MasteryRecipeEntries(recipes);
            Dictionary<int, MasteryRecipeTable.Entry> client = MasteryRecipeEntries(ClientTableRows
                .MasteryRecipes(ClientTableFiles.Root(playedReader, xmlReader, ClientTableRows.MasteryRecipeFile), ClientTableFiles.RowPick())
                .Select(recipe => ((int) recipe.id, recipe)));
            Console.WriteLine(ClientTableRows.Compare(client, pack, ("masteryType", entry => entry.Type),
                    ("exceptRewardExp", entry => entry.NoRewardExp), ("requireMastery", entry => entry.RequiredMastery),
                    ("requireMeso", entry => entry.RequiredMeso), ("requireQuest", entry => string.Join(",", entry.RequiredQuests)),
                    ("requireLevel", entry => entry.RequiredLevel), ("rewardExp", entry => entry.RewardExp),
                    ("rewardMastery", entry => entry.RewardMastery), ("highPropLimitCount", entry => entry.HighRateLimitCount),
                    ("normalPropLimitCount", entry => entry.NormalRateLimitCount), ("habitatMapId", entry => string.Join(",", entry.HabitatMapId)),
                    ("requireItem", entry => string.Join(",", entry.RequiredItems)), ("rewardItem", entry => string.Join(",", entry.RewardItems)))
                .Line("masteryreceipe"));
            return new MasteryRecipeTable(client);
        }
        return new MasteryRecipeTable(MasteryRecipeEntries(recipes));
    }

    private static Dictionary<int, MasteryRecipeTable.Entry> MasteryRecipeEntries(IEnumerable<(int Id, MasteryRecipe Recipe)> recipes) {
        var results = new Dictionary<int, MasteryRecipeTable.Entry>();
        foreach ((int id, MasteryRecipe recipe) in recipes) {
            var requiredItems = new List<ItemComponent>();
            ItemComponent? requiredItem1 = ParseMasteryIngredient(recipe.requireItem1);
            if (requiredItem1 != null) requiredItems.Add(requiredItem1);
            ItemComponent? requiredItem2 = ParseMasteryIngredient(recipe.requireItem2);
            if (requiredItem2 != null) requiredItems.Add(requiredItem2);
            ItemComponent? requiredItem3 = ParseMasteryIngredient(recipe.requireItem3);
            if (requiredItem3 != null) requiredItems.Add(requiredItem3);
            ItemComponent? requiredItem4 = ParseMasteryIngredient(recipe.requireItem4);
            if (requiredItem4 != null) requiredItems.Add(requiredItem4);
            ItemComponent? requiredItem5 = ParseMasteryIngredient(recipe.requireItem5);
            if (requiredItem5 != null) requiredItems.Add(requiredItem5);

            var rewardItems = new List<ItemComponent>();
            ItemComponent? rewardItem1 = ParseMasteryIngredient(recipe.rewardItem1);
            if (rewardItem1 != null) rewardItems.Add(rewardItem1);
            ItemComponent? rewardItem2 = ParseMasteryIngredient(recipe.rewardItem2);
            if (rewardItem2 != null) rewardItems.Add(rewardItem2);
            ItemComponent? rewardItem3 = ParseMasteryIngredient(recipe.rewardItem3);
            if (rewardItem3 != null) rewardItems.Add(rewardItem3);
            ItemComponent? rewardItem4 = ParseMasteryIngredient(recipe.rewardItem4);
            if (rewardItem4 != null) rewardItems.Add(rewardItem4);
            ItemComponent? rewardItem5 = ParseMasteryIngredient(recipe.rewardItem5);
            if (rewardItem5 != null) rewardItems.Add(rewardItem5);

            var entry = new MasteryRecipeTable.Entry(
                Id: (int) id,
                Type: (MasteryType) recipe.masteryType,
                NoRewardExp: recipe.exceptRewardExp,
                RequiredMastery: recipe.requireMastery,
                RequiredMeso: recipe.requireMeso,
                RequiredQuests: recipe.requireQuest,
                // The client loads requireLevel and puts 50 in its place for pet taming (CMasteryReceipe::Load).
                RequiredLevel: (short) ((MasteryType) recipe.masteryType == MasteryType.PetTaming ? 50 : recipe.requireLevel),
                RewardExp: recipe.rewardExp,
                RewardMastery: recipe.rewardMastery,
                HighRateLimitCount: recipe.highPropLimitCount,
                NormalRateLimitCount: recipe.normalPropLimitCount,
                RequiredItems: requiredItems,
                HabitatMapId: recipe.habitatMapId,
                RewardItems: rewardItems);

            results.Add((int) id, entry);
        }

        return results;
    }

    private static ItemComponent? ParseMasteryIngredient(IReadOnlyList<string> ingredientArray) {
        if (ingredientArray.Count == 0 || ingredientArray[0] == "0") {
            return null;
        }

        string[] idAndTag = ingredientArray[0].Split(":");
        int id = int.Parse(idAndTag[0]);
        string tag = idAndTag.Length > 1 ? idAndTag[1] : string.Empty;
        if (!short.TryParse(ingredientArray[1], out short rarity)) {
            rarity = 1;
        }
        if (!int.TryParse(ingredientArray[2], out int amount)) {
            amount = 1;
        }

        return new ItemComponent(
            ItemId: id,
            Rarity: rarity,
            Amount: amount,
            Tag: string.IsNullOrWhiteSpace(tag) ? ItemTag.None : Enum.Parse<ItemTag>(tag));
    }

    private static ItemComponent? ParseMasteryIngredient(IReadOnlyList<int> ingredientArray) {
        if (ingredientArray.Count == 0 || ingredientArray[0] == 0) {
            return null;
        }

        return new ItemComponent(
            ItemId: ingredientArray[0],
            Rarity: (short) ingredientArray[1],
            Amount: ingredientArray[2],
            Tag: ItemTag.None);
    }

    private MasteryRewardTable ParseMasteryReward() {
        var results = new Dictionary<MasteryType, IReadOnlyDictionary<int, MasteryRewardTable.Entry>>();
        foreach ((Parser.Enum.MasteryType type, MasteryReward reward) in parser.ParseMasteryReward()) {
            var masteryLevelDictionary = new Dictionary<int, MasteryRewardTable.Entry>();
            foreach (MasteryLevel level in reward.v) {
                masteryLevelDictionary.Add(level.grade, new MasteryRewardTable.Entry(
                    Value: level.value,
                    ItemId: level.rewardJobItemID,
                    ItemRarity: level.rewardJobItemRank,
                    ItemAmount: level.rewardJobItemCount));
            }
            results.Add((MasteryType) type, masteryLevelDictionary);
        }
        return new MasteryRewardTable(results);
    }

    private MasteryDifferentialFactorTable ParseMasteryDifferentialFactor() {
        var results = new Dictionary<int, MasteryDifferentialFactorTable.Entry>();
        foreach ((int id, MasteryDifferentialFactor factor) in parser.ParseMasteryDifferentialFactor()) {
            results.Add(id, new MasteryDifferentialFactorTable.Entry(
                Differential: factor.differential,
                Factor: factor.factor));
        }
        return new MasteryDifferentialFactorTable(results);
    }

    // One row of table/guildevent.xml: the event id and the map its entry (Guild 100) goes to.
    public static GuildTable.Event MapGuildEvent(int id, Maple2.File.Parser.Xml.Table.GuildEvent guildEvent) {
        return new GuildTable.Event(Id: id, MapId: guildEvent.mapCode);
    }

    // One row of table/guildbuff.xml. duration and cooltime are minutes, as the client reads them.
    public static GuildTable.Buff MapGuildBuff(GuildBuff buff) {
        return new GuildTable.Buff(
            Id: buff.additionalEffectId,
            Level: buff.additionalEffectLevel,
            RequireLevel: buff.requireLevel,
            Cost: buff.cost,
            UpgradeCost: buff.upgradeCost,
            Duration: buff.duration,
            Cooldown: buff.cooltime);
    }

    private GuildTable ParseGuildTable() {
        // Dictionary<short, int> expTable = parser.ParseGuildExp()
        //     .ToDictionary(entry => (short) entry.Id, entry => entry.Item.value);

        var guildBuffs = new Dictionary<int, IReadOnlyDictionary<short, GuildTable.Buff>>();
        foreach ((int id, IEnumerable<GuildBuff> buffs) in tables.Parser("guildbuff.xml").ParseGuildBuff()) {
            var buffLevels = new Dictionary<short, GuildTable.Buff>();
            foreach (GuildBuff buff in buffs) {
                buffLevels[buff.level] = MapGuildBuff(buff);
            }
            guildBuffs.Add(id, buffLevels);
        }

        var guildHouses = new Dictionary<int, IReadOnlyDictionary<int, GuildTable.House>>();
        foreach ((int rank, IEnumerable<GuildHouse> houses) in parser.ParseGuildHouse()) {
            var themes = new Dictionary<int, GuildTable.House>();
            foreach (GuildHouse house in houses) {
                themes.Add(house.theme, new GuildTable.House(
                    MapId: house.fieldID,
                    RequireLevel: house.upgradeReqGuildLevel,
                    UpgradeCost: house.upgradeCost,
                    ReThemeCost: house.rethemeCost,
                    Facilities: house.facility));
            }
            guildHouses.Add(rank, themes);
        }

        var guildNpcs = new Dictionary<GuildNpcType, IReadOnlyDictionary<short, GuildTable.Npc>>();
        foreach ((Parser.Enum.GuildNpcType type, IEnumerable<GuildNpc> npcs) in tables.Parser("guildnpc.xml").ParseGuildNpc()) {
            var levels = new Dictionary<short, GuildTable.Npc>();
            foreach (GuildNpc npc in npcs) {
                levels.Add(npc.level, new GuildTable.Npc(
                    Type: (GuildNpcType) type,
                    Level: npc.level,
                    RequireGuildLevel: npc.requireGuildLevel,
                    RequireHouseLevel: npc.requireHouseLevel,
                    UpgradeCost: npc.upgradeCost));
            }
            guildNpcs.Add((GuildNpcType) type, levels);
        }

        var guildProperties = new SortedDictionary<short, GuildTable.Property>();
        foreach ((int level, GuildProperty property) in parser.ParseGuildProperty()) {
            var entry = new GuildTable.Property(
                Level: property.level,
                Experience: property.accumExp,
                Capacity: property.capacity,
                FundMax: property.fundMax,
                DonateMax: property.donationMax,
                CheckInExp: property.attendGuildExp,
                WinMiniGameExp: property.winMiniGameGuildExp,
                LoseMiniGameExp: property.loseMiniGameGuildExp,
                RaidExp: property.raidGuildExp,
                CheckInFund: property.attendGuildFund,
                WinMiniGameFund: property.winMiniGameGuildFund,
                LoseMiniGameFund: property.loseMiniGameGuildFund,
                RaidFund: property.raidGuildFund,
                CheckInPlayerExpRate: property.attendUserExpFactor,
                DonatePlayerExpRate: property.donationUserExpFactor,
                CheckInCoin: property.attendGuildCoin,
                DonateCoin: property.donateGuildCoin,
                WinMiniGameCoin: property.winMiniGameGuildCoin,
                LoseMiniGameCoin: property.loseMiniGameGuildCoin);
            guildProperties.Add((short) level, entry);
        }

        var guildEvents = new Dictionary<int, GuildTable.Event>();
        foreach ((int id, Maple2.File.Parser.Xml.Table.GuildEvent guildEvent) in parser.ParseGuildEvent()) {
            guildEvents[id] = MapGuildEvent(id, guildEvent);
        }

        Maple2.File.IO.Crypto.Common.PackFileEntry? factorEntry = xmlReader.Files.FirstOrDefault(file =>
            file.Name.Equals("table/guildquestrewardfactor.xml", StringComparison.OrdinalIgnoreCase));
        Dictionary<short, GuildTable.QuestRewardFactor> questRewardFactors =
            factorEntry == null ? [] : GuildQuestRewardFactors(xmlReader.GetXmlDocument(factorEntry));
        Maple2.File.IO.Crypto.Common.PackFileEntry? raidEntry = xmlReader.Files.FirstOrDefault(file =>
            file.Name.Equals("table/guildraid.xml", StringComparison.OrdinalIgnoreCase));
        Dictionary<int, GuildTable.Raid> raids = raidEntry == null ? [] : GuildRaids(xmlReader.GetXmlDocument(raidEntry));
        Maple2.File.IO.Crypto.Common.PackFileEntry? contributionEntry = xmlReader.Files.FirstOrDefault(file =>
            file.Name.Equals("table/guildcontribution.xml", StringComparison.OrdinalIgnoreCase));
        Dictionary<string, int> contributions =
            contributionEntry == null ? [] : GuildContributions(xmlReader.GetXmlDocument(contributionEntry));

        return new GuildTable(
            Buffs: guildBuffs,
            Houses: guildHouses,
            Npcs: guildNpcs,
            Properties: guildProperties,
            Events: guildEvents,
            QuestRewardFactors: questRewardFactors,
            Raids: raids,
            Contributions: contributions);
    }

    // The parser has no guildcontribution.xml; its rows are read here as CGuildXmlData::LoadGuildContribution reads
    // them (guilddef_2.cpp:603): one contribution row per type, of the enabled features and locale. The client
    // parses the type without case (commonenum.cpp:688) and stores contribution[kind] = value (guilddef_2.cpp:616),
    // so of two rows whose types differ only by case the last one counts, under its own spelling.
    public static Dictionary<string, int> GuildContributions(XmlDocument document) {
        var results = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (XmlElement node in document.SelectNodes("ms2/contribution")?.OfType<XmlElement>() ?? []) {
            if (!FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) || !FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"))) {
                continue;
            }
            string type = node.GetAttribute("type");
            if (type.Length == 0 || !int.TryParse(node.GetAttribute("value"), out int value)) {
                continue;
            }
            results.Remove(type);
            results[type] = value;
        }
        return results;
    }

    // The parser has no guildraid.xml; its rows are read here as CGuildXmlData::GuildRaid reads them
    // (guilddef_2.cpp:433): one guildRaid row per dungeon room, of the enabled features and locale.
    public static Dictionary<int, GuildTable.Raid> GuildRaids(XmlDocument document) {
        var results = new Dictionary<int, GuildTable.Raid>();
        foreach (XmlElement node in document.SelectNodes("ms2/guildRaid")?.OfType<XmlElement>() ?? []) {
            if (!FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) || !FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"))) {
                continue;
            }
            if (!int.TryParse(node.GetAttribute("dungeonRoomID"), out int roomId) || roomId <= 0) {
                continue;
            }
            int.TryParse(node.GetAttribute("clearRaidPoint"), out int point);
            results[roomId] = new GuildTable.Raid(
                DungeonRoomId: roomId,
                ClearRaidPoint: point,
                ClearGuildFund: Factor(node, "clearGuildFund"),
                ClearGuildExp: Factor(node, "clearGuildExp"));
        }
        return results;

        static float Factor(XmlElement node, string name) {
            return float.TryParse(node.GetAttribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 1f;
        }
    }

    // The parser has no guildquestrewardfactor.xml; its rows are read here as CGuildXmlData::LoadGuildQuestRewardFactor
    // reads them (guilddef_2.cpp:581): one guildNpc row per level below 300, of the enabled features and locale.
    public static Dictionary<short, GuildTable.QuestRewardFactor> GuildQuestRewardFactors(XmlDocument document) {
        var results = new Dictionary<short, GuildTable.QuestRewardFactor>();
        foreach (XmlElement node in document.SelectNodes("ms2/guildNpc")?.OfType<XmlElement>() ?? []) {
            if (!FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) || !FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"))) {
                continue;
            }
            if (!short.TryParse(node.GetAttribute("level"), out short level) || level < 0 || level >= 300) {
                continue;
            }
            results[level] = new GuildTable.QuestRewardFactor(
                GuildExp: Factor(node, "guildExpFactor"),
                UserExp: Factor(node, "userExpFactor"),
                GuildFund: Factor(node, "guildFundFactor"),
                UserMeso: Factor(node, "userMesoFactor"),
                GuildCoin: Factor(node, "GuildCoinFactor"));
        }
        return results;

        static float Factor(XmlElement node, string name) {
            return float.TryParse(node.GetAttribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 0f;
        }
    }

    private FishingRodTable ParseFishingRod() {
        var results = new Dictionary<int, FishingRodTable.Entry>();
        foreach ((int id, FishingRod rod) in tables.Parser("fishingrod.xml").ParseFishingRod()) {
            var entry = new FishingRodTable.Entry(
                ItemId: rod.itemCode,
                MinMastery: rod.fishMasteryLimit,
                AddMastery: rod.addFishMastery,
                ReduceTime: rod.reduceFishingTime);
            results.Add(id, entry);
        }
        return new FishingRodTable(results);
    }

    // The played client lists its enchant scrolls in its own table/enchantscroll.xml: a scroll only the client lists is
    // added (the server's Server/enchantScroll.xml already has its rates), a scroll both list takes the client's values
    // (row for row by feature and locale, so the filter picks among a scroll's rows as before), a scroll only the data
    // folder lists stays. Same locale as
    // the data folder: the data folder's table alone.
    private EnchantScrollTable ParseEnchantScrollTable() {
        XmlDocument? client = ClientListedRows.PlayedTableForLocale(playedReader, "enchantscroll.xml", xml => xml);
        EnchantScrollTable table = EnchantScrolls(xmlReader.GetString(xmlReader.GetEntry("table/enchantscroll.xml")), client, PackTables.Locale,
            ServerEnchantScroll.Read(serverReader), out ClientListedRows.Counts? counts);
        ReportClientListed("enchantscroll.xml", counts);
        return table;
    }

    public static EnchantScrollTable EnchantScrolls(string packXml, XmlDocument? client, string packLocale,
            Dictionary<int, ServerEnchantScroll.Entry> serverRows, out ClientListedRows.Counts? counts) {
        var results = new Dictionary<int, EnchantScrollMetadata>();
        EnchantScrollRoot root = ClientListedRows.Read<EnchantScrollRoot>(packXml, client, "scroll", "id", xml => xml, packLocale, out counts);
        foreach (EnchantScroll scroll in root.scroll) {
            int id = scroll.id;
            int[] enchants = scroll.grade.ToArray();
            Array.Sort(enchants); // Just in case
            ServerEnchantScroll.Entry? serverRow = serverRows.TryGetValue(id, out ServerEnchantScroll.Entry row) ? row : null;
            var metadata = new EnchantScrollMetadata(
                Type: (EnchantScrollType) scroll.scrollType,
                MinLevel: scroll.minLv,
                MaxLevel: scroll.maxLv,
                Enchants: enchants,
                ItemTypes: scroll.slot,
                Rarities: scroll.rank,
                Rates: ServerEnchantScroll.RatesFor(serverRow, enchants),
                DisableBreak: serverRow?.DisableBreak ?? false);
            results.Add(id, metadata);
        }

        return new EnchantScrollTable(results);
    }

    private ItemRemakeScrollTable ParseItemRemakeScrollTable() {
        var results = new Dictionary<int, ItemRemakeScrollMetadata>();
        foreach ((int id, ItemRemakeScroll scroll) in tables.Parser("itemremakescroll.xml").ParseItemRemakeScroll()) {
            results.Add(id, new ItemRemakeScrollMetadata(
                MinLevel: scroll.minLv,
                MaxLevel: scroll.maxLv,
                ItemTypes: scroll.slot,
                Rarities: scroll.rank,
                RollAttribute: scroll.addOpKind == 1,
                RollValueType: (RollValueType) scroll.addOpValue,
                OnlyPet: scroll.onlyPet) {
                ItemIds = scroll.item ?? [],
            });
        }

        return new ItemRemakeScrollTable(results);
    }

    private ItemRepackingScrollTable ParseItemRepackingScrollTable() {
        var results = new Dictionary<int, ItemRepackingScrollMetadata>();
        foreach ((int id, ItemRepackingScroll scroll) in parser.ParseItemRepackingScroll()) {
            results.Add(id, new ItemRepackingScrollMetadata(
                MinLevel: scroll.minLv,
                MaxLevel: scroll.maxLv,
                ItemTypes: scroll.slot,
                Rarities: scroll.rank,
                IsPet: scroll.petType));
        }

        return new ItemRepackingScrollTable(results);
    }

    private ItemSocketScrollTable ParseItemSocketScrollTable() {
        // The sockets opened and the chance come from the server pack's copy (openCount, successProb). A scroll with
        // no server row is left out, so the server refuses it as an unknown scroll (chosen here; every KR row has one).
        Dictionary<int, ServerItemSocketScroll.Entry> serverRows = ServerItemSocketScroll.Read(serverReader);
        var results = new Dictionary<int, ItemSocketScrollMetadata>();
        var clientIds = new HashSet<int>();
        foreach ((int id, ItemSocketScroll scroll) in parser.ParseItemSocketScroll()) {
            clientIds.Add(id);
            if (!serverRows.TryGetValue(id, out ServerItemSocketScroll.Entry serverRow)) {
                continue;
            }
            results.Add(id, new ItemSocketScrollMetadata(
                MinLevel: scroll.minLv,
                MaxLevel: scroll.maxLv,
                ItemTypes: scroll.slot,
                Rarities: scroll.rank,
                SocketCount: serverRow.OpenCount,
                TradableCountDeduction: scroll.tradableCountDeduction,
                SuccessRate: serverRow.SuccessProb));
        }
        if (ServerItemSocketScroll.MissingWarning(clientIds.Count, results.Count) is { } warning) {
            Console.WriteLine(warning);
        }

        return new ItemSocketScrollTable(results);
    }

    // The played client's table/itemexchangescrolltable.xml (else the data pack's), read as the client's loader reads it
    // (CItemExchangeScrollTable::Load, ClientTables.ExchangeScrollTable): a later available row of an id replaces the
    // earlier one, and a required item needs "id[:tag],rank,count" with an id. The client's loader skips the rank of a
    // required item; the server keeps reading it as the item's rarity (1 when it is no number), as before.
    private ItemExchangeScrollTable ParseItemExchangeScrollTable() {
        var results = new Dictionary<int, ItemExchangeScrollMetadata>();
        foreach ((int id, ClientTables.ExchangeScrollTable.Row row) in ClientTables.ExchangeScrollTable.Read(ClientTableFiles.Root(playedReader, xmlReader, ClientTableSource.ItemExchangeScroll), ClientTableFiles.RowPick())) {
            var requiredItems = new List<ItemComponent>();
            foreach (ClientTables.ExchangeScrollTable.Ingredient item in row.Require) {
                if (!short.TryParse(item.Rank, out short rarity)) {
                    rarity = 1;
                }
                requiredItems.Add(new ItemComponent(
                    ItemId: (int) item.Id,
                    Tag: string.IsNullOrWhiteSpace(item.Tag) ? ItemTag.None : Enum.Parse<ItemTag>(item.Tag),
                    Rarity: rarity,
                    Amount: (int) item.Count));
            }

            ClientTables.ExchangeScrollTable.ItemRef recipe = row.Recipe ?? default;
            ClientTables.ExchangeScrollTable.ItemRef reward = row.Exchange ?? default;
            results.Add(id, new ItemExchangeScrollMetadata(
                RecipeScroll: new ItemComponent(
                    ItemId: (int) recipe.Id,
                    Rarity: (short) recipe.Rank,
                    Amount: recipe.Count,
                    Tag: ItemTag.None),
                RewardItem: new ItemComponent(
                    ItemId: (int) reward.Id,
                    Rarity: (short) reward.Rank,
                    Amount: reward.Count,
                    Tag: ItemTag.None),
                TradeCountDeduction: row.TradableCountDeduction,
                RequiredMeso: row.Meso,
                RequiredItems: requiredItems,
                Type: ExchangeScrollType(row.Type),
                MaxGrade: row.MaxGrade,
                RequireEquip: row.RequireEquip is { Id: > 0 } equip
                    ? new ItemComponent(ItemId: (int) equip.Id, Rarity: (short) equip.Rank, Amount: equip.Count, Tag: ItemTag.None)
                    : null));
        }
        return new ItemExchangeScrollTable(results);
    }

    // The client's row types (Parse_14021a270): exchange 1, upgrade 2, trading 3; another name is type 0 there, which
    // the server has no type for, so such a row is read as an exchange (chosen here).
    public static global::Maple2.Model.Metadata.ItemExchangeScrollType ExchangeScrollType(ClientTables.ExchangeScrollTable.Kind type) {
        return type switch {
            ClientTables.ExchangeScrollTable.Kind.Upgrade => global::Maple2.Model.Metadata.ItemExchangeScrollType.Upgrade,
            ClientTables.ExchangeScrollTable.Kind.Trading => global::Maple2.Model.Metadata.ItemExchangeScrollType.Trading,
            _ => global::Maple2.Model.Metadata.ItemExchangeScrollType.Exchange,
        };
    }

    // The type names the client reads for its row types (Parse_14021a270): exchange 1, upgrade 2, trading 3. The
    // parser's other names ("updated") are no client type; such a row is read as an exchange (chosen here).
    public static global::Maple2.Model.Metadata.ItemExchangeScrollType ExchangeScrollType(global::Maple2.File.Parser.Enum.ItemExchangeScrollType type) {
        return type switch {
            global::Maple2.File.Parser.Enum.ItemExchangeScrollType.upgrade => global::Maple2.Model.Metadata.ItemExchangeScrollType.Upgrade,
            global::Maple2.File.Parser.Enum.ItemExchangeScrollType.trading => global::Maple2.Model.Metadata.ItemExchangeScrollType.Trading,
            _ => global::Maple2.Model.Metadata.ItemExchangeScrollType.Exchange,
        };
    }

    private PremiumClubTable ParsePremiumClubTable() {
        var premiumClubBuffs = new Dictionary<int, PremiumClubTable.Buff>();
        foreach ((int id, PremiumClubEffect buff) in tables.Parser("vipbenefiteffecttable.xml").ParsePremiumClubEffect()) {
            premiumClubBuffs.Add(id, new PremiumClubTable.Buff(
                Id: buff.effectID,
                Level: buff.effectLevel));
        }

        var premiumClubItems = new Dictionary<int, PremiumClubTable.Item>();
        foreach ((int id, PremiumClubItem item) in tables.Parser("vipbenefititemtable.xml").ParsePremiumClubItem()) {
            premiumClubItems.Add(id, new PremiumClubTable.Item(
                Id: item.itemID,
                Amount: item.itemCount,
                Rarity: item.itemRank,
                Period: 0));
        }

        var premiumClubPackages = new Dictionary<int, PremiumClubTable.Package>();
        foreach ((int id, PremiumClubPackage package) in tables.Parser("vipgoodstable.xml").ParsePremiumClubPackage()) {
            DateTime startTime = DateTime.TryParseExact(package.salesStartDate, "yyyy-MM-dd-HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out startTime) ? startTime : DateTime.MinValue;
            DateTime endTime = DateTime.TryParseExact(package.salesEndDate, "yyyy-MM-dd-HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out endTime) ? endTime : DateTime.MinValue;
            var items = new List<PremiumClubTable.Item>();
            for (int item = 0; item < package.bonusItemID.Length; item++) {
                items.Add(new PremiumClubTable.Item(
                    Id: package.bonusItemID[item],
                    Amount: package.bonusItemCount[item],
                    Rarity: package.bonusItemRank[item],
                    Period: package.bonusItemPeriod[item]));
            }
            premiumClubPackages.Add(id, new PremiumClubTable.Package(
                Disabled: package.disable,
                StartDate: startTime.ToEpochSeconds(),
                EndDate: endTime.ToEpochSeconds(),
                Period: package.vipPeriod,
                Price: package.price,
                SalePrice: package.salePrice,
                RedMeret: package.priceType == PremiumClubPriceType.RedMeret,
                BuyLimit: package.buyLimit,
                BuyLimitResetType: (ResetType) package.buyLimitResetType,
                BonusItems: items));
        }

        return new PremiumClubTable(premiumClubBuffs, premiumClubItems, premiumClubPackages);
    }

    // The item ids of the played client's item data (PlayedClientItems), null without a played client or when
    // its pack has no item data.
    private HashSet<int>? PlayedItemIds() {
        if (playedReader == null) {
            return null;
        }
        HashSet<int> playedItemIds = PlayedItemIndex.Of(playedReader).Ids;
        return playedItemIds.Count == 0 ? null : playedItemIds;
    }

    private ColorPaletteTable ParseColorPaletteTable() {
        var results = new Dictionary<int, IReadOnlyDictionary<int, ColorPaletteTable.Entry>>();
        TableParser source = tables.Parser("colorpalette.xml");
        Add(source.ParseColorPalette());
        // A region with a table/<region>/colorpalette_achieve.xml loads it after the base file: its palettes replace the
        // base file's of the same id (NA: 2, 3, 4, 5 and 10) and it adds the trophy palette 100000000.
        if (tables.HasFile("colorpalette.xml", $"table/{FeatureLocaleFilter.Locale.ToLowerInvariant()}/colorpalette_achieve.xml")) {
            Add(source.ParseColorPaletteAchieve());
        }
        return new ColorPaletteTable(results) { ClientRows = tables.ClientRows("colorpalette.xml") };

        void Add(IEnumerable<(int Id, ColorPalette Palette)> palettes) {
            foreach ((int id, ColorPalette palette) in palettes) {
                Dictionary<int, ColorPaletteTable.Entry> rows = ColorRows(palette);
                if (rows.Count > 0) {
                    results[id] = rows;
                }
            }
        }
    }

    // The rows of a palette by their colorSN. The client keeps the last of two with one number (CColorPaletteInfo::AddColor,
    // commonfiles/itemdatatable.cpp:303).
    public static Dictionary<int, ColorPaletteTable.Entry> ColorRows(ColorPalette palette) {
        var rows = new Dictionary<int, ColorPaletteTable.Entry>();
        foreach (ColorPalette.Color color in palette.color) {
            rows[color.colorSN] = new ColorPaletteTable.Entry(
                Primary: ParseColor(color.ch0),
                Secondary: ParseColor(color.ch1),
                Tertiary: ParseColor(color.ch2),
                AchieveId: color.achieveID,
                AchieveGrade: color.achieveGrade) {
                EyePrimary = color.ch0_eye.IsEmpty ? null : ParseColor(color.ch0_eye),
                EyeTertiary = color.ch2_eye.IsEmpty ? null : ParseColor(color.ch2_eye),
            };
        }
        return rows;
    }

    private static Color ParseColor(System.Drawing.Color color) {
        return new Color(color.B, color.G, color.R, color.A);
    }

    private MeretMarketCategoryTable ParseMeretMarketCategoryTable() {
        var results = new Dictionary<int, IReadOnlyDictionary<int, MeretMarketCategoryTable.Tab>>();
        foreach ((int id, MeretMarketCategory category) in parser.ParseMeretMarketCategory()) {
            foreach (MeretMarketCategory.Tab tab in category.tab) {
                var subTabIds = new List<int>();
                foreach (MeretMarketCategory.Tab subTab in tab.tab) {
                    var subTabEntry = new MeretMarketCategoryTable.Tab(
                        Categories: subTab.category,
                        SortGender: subTab.sortGender,
                        SortJob: subTab.sortJob,
                        SubTabIds: []);
                    subTabIds.Add(subTab.id);
                    if (!results.ContainsKey(id)) {
                        results.Add(id, new Dictionary<int, MeretMarketCategoryTable.Tab> {
                            {subTab.id, subTabEntry},
                        });
                    } else {
                        (results[id] as Dictionary<int, MeretMarketCategoryTable.Tab>)!.Add(subTab.id, subTabEntry);
                    }
                }
                var tabEntry = new MeretMarketCategoryTable.Tab(
                    Categories: tab.category,
                    SortGender: tab.sortGender,
                    SortJob: tab.sortJob,
                    SubTabIds: subTabIds.ToArray());

                if (!results.ContainsKey(id)) {
                    results.Add(id, new Dictionary<int, MeretMarketCategoryTable.Tab> {
                        {tab.id, tabEntry},
                    });
                } else {
                    (results[id] as Dictionary<int, MeretMarketCategoryTable.Tab>)!.Add(tab.id, tabEntry);
                }
            }
        }
        return new MeretMarketCategoryTable(results);
    }

    private ShopBeautyCouponTable ParseShopBeautyCouponTable() {
        var results = new Dictionary<int, IReadOnlyList<int>>();
        foreach ((int id, ShopBeautyCoupon coupon) in tables.Parser("shop_beautycoupon.xml").ParseShopBeautyCoupon()) {
            results.Add(id, new List<int>(coupon.item.Select(item => item.id)));
        }

        return new ShopBeautyCouponTable(results);
    }

    // The played client's table/gacha_info.xml (else the data pack's), read as the client's loader reads it
    // (ItemGachaBoxTable::Load, ClientTables.GachaBoxTable): one row per random box id by the client's locale and
    // feature pick. The client's coin amount is 1 when a row names none; a row with no coin item keeps 0 here (chosen
    // here: a dismantle would otherwise list one of item 0, ItemDismantleHandler.GetReward).
    private GachaInfoTable ParseGachaInfoTable() {
        var results = new Dictionary<int, GachaInfoTable.Entry>();
        foreach ((int randomBoxId, ClientTables.GachaBoxTable.Box box) in ClientTables.GachaBoxTable.Read(ClientTableFiles.Root(playedReader, xmlReader, ClientTableSource.GachaInfo), ClientTableFiles.RowPick())) {
            results.Add(randomBoxId, new GachaInfoTable.Entry(
                RandomBoxGroup: (byte) box.RandomBoxGroup,
                DropBoxId: (int) box.IndividualDropBoxId,
                ShopId: (int) box.ShopId,
                CoinItemId: (int) box.CoinItemId,
                CoinItemAmount: box.CoinItemId == 0 ? 0 : (int) box.CoinItemAmount));
        }

        return new GachaInfoTable(results);
    }

    // The client tables the server reads through ClientTables (file names under table/).
    internal static class ClientTableSource {
        public const string GachaInfo = "gacha_info.xml";
        public const string ItemExchangeScroll = "itemexchangescrolltable.xml";
        public const string ItemEnchantTransform = "itemenchanttransform.xml";
    }

    private FurnishingShopTable ParseFurnishingShopTable() {
        var results = new Dictionary<int, FurnishingShopTable.Entry>();
        foreach ((int id, ShopFurnishing shop) in parser.ParseFurnishingShopUgcAll().Concat(parser.ParseFurnishingShopMaid())) {
            results.Add(id, new FurnishingShopTable.Entry(
                ItemId: shop!.id,
                Buyable: shop.ugcHousingBuy,
                FurnishingTokenType: (FurnishingCurrencyType) shop.ugcHousingMoneyType,
                Price: shop.ugcHousingDefaultPrice
            ));
        }

        if (playedReader == null) {
            return new FurnishingShopTable(results);
        }

        // The played client's own price table: shop_Maid.xml, then shop_UGCAll.xml, as the client loads them
        // (CPriceTable::Load, commonfiles/pricetable.cpp:53), from the pack's table folder or its region folder.
        var clientRows = new List<FurnishingShopTable.Entry>();
        foreach (string file in new[] { "shop_maid.xml", "shop_ugcall.xml" }) {
            foreach (Maple2.File.IO.Crypto.Common.PackFileEntry entry in playedReader.Files.Where(entry => {
                string[] parts = entry.Name.ToLowerInvariant().Split('/');
                return parts.Length is 2 or 3 && parts[0] == "table" && parts[^1] == file;
            })) {
                foreach (XmlNode node in playedReader.GetXmlDocument(entry).SelectNodes("ms2/key")!) {
                    if (node is not XmlElement row) continue;
                    FurnishingShopTable.Entry? clientRow = FurnishingShopTable.ClientRow(row.GetAttribute("id"), row.GetAttribute("ugcHousingBuy"),
                        row.GetAttribute("ugcHousingDefaultPrice"), row.GetAttribute("ugcHousingMoneyType"));
                    if (clientRow != null) {
                        clientRows.Add(clientRow);
                    }
                }
            }
        }
        Dictionary<int, FurnishingShopTable.Entry> merged = FurnishingShopTable.WithClientRows(results, clientRows);
        int changed = merged.Count(entry => !results.TryGetValue(entry.Key, out FurnishingShopTable.Entry? old) || old != entry.Value);
        Console.WriteLine($"furnishing shop: {clientRows.Count} rows from the played client's price table, {changed} differ from the server pack's");
        return new FurnishingShopTable(merged);
    }

    private InsigniaTable ParseInsigniaTable() {
        var results = new Dictionary<int, InsigniaTable.Entry>();
        foreach ((int id, NameTagSymbol symbol) in tables.Parser("nametagsymbol.xml").ParseNameTagSymbol()) {
            results.Add(id, new InsigniaTable.Entry(
                Type: (InsigniaConditionType) symbol.conditionType,
                Code: symbol.code,
                BuffId: symbol.buffID,
                BuffLevel: symbol.buffLv));
        }

        return new InsigniaTable(results);
    }

    private ExpTable ParseExpTable() {
        var baseResults = new Dictionary<int, IReadOnlyDictionary<int, long>>();
        foreach ((int tableId, ExpBaseTable table) in parser.ParseExpBaseTable()) {
            foreach (ExpBaseTable.Base tableBase in table.@base) {
                if (!baseResults.ContainsKey(tableId)) {
                    baseResults.Add(tableId, new Dictionary<int, long>{
                            {tableBase.level, tableBase.exp},
                    });
                } else {
                    (baseResults[tableId] as Dictionary<int, long>)!.Add(tableBase.level, tableBase.exp);
                }
            }
        }

        var nextExpResults = new Dictionary<int, long>();
        foreach ((int level, NextExp entry) in parser.ParseNextExp()) {
            nextExpResults.Add(entry.level, entry.value);
        }
        return new ExpTable(baseResults, nextExpResults);
    }

    private CommonExpTable ParseCommonExpTable() {
        var results = new Dictionary<ExpType, CommonExpTable.Entry>();
        // Every row is kept, the construct row too: decorating exp is switched by the ConstructExp row of the feature
        // server table at run time (ExperienceManager.AddConstructExp).
        foreach ((CommonExpType type, CommonExp exp) in parser.ParseCommonExp()) {
            ExpType expType = ToExpType(type);
            results.Add(expType, new CommonExpTable.Entry(ExpTableId: exp.expTableID, Factor: exp.factor));
        }
        return new CommonExpTable(results);
    }

    private static ExpType ToExpType(CommonExpType commonExpType) {
        if (Enum.TryParse(commonExpType.ToString(), out ExpType expType)) {
            return expType;
        }
        return ExpType.none;
    }

    private UgcDesignTable ParseUgcDesignTable() {
        var results = new Dictionary<int, UgcDesignTable.Entry>();
        foreach ((int id, UgcDesign design) in parser.ParseUgcDesign()) {
            results.Add(id, new UgcDesignTable.Entry(
                ItemRarity: design.itemGrade,
                CurrencyType: (MeretMarketCurrencyType) design.priceType,
                CreatePrice: design.salePrice < design.price ? design.salePrice : design.price,
                MarketMinPrice: design.marketMinPrice,
                MarketMaxPrice: design.marketMaxPrice,
                Visible: design.visible));
        }
        if (playedReader == null) {
            return new UgcDesignTable(results);
        }

        // With a played client the designs are its table's (ClientTableRows.UgcDesigns): the items its design window
        // lists, with the grade, currency and prices it shows; the price charged is the one the window or the
        // blueprint dialog shows (ClientTableRows.CreatePrice).
        var client = new Dictionary<int, UgcDesignTable.Entry>();
        foreach ((int id, ClientTableRows.UgcDesign design) in
                 ClientTableRows.UgcDesigns(ClientTableFiles.Root(playedReader, xmlReader, ClientTableRows.UgcDesignFile), ClientTableFiles.RowPick())) {
            client[id] = new UgcDesignTable.Entry(
                ItemRarity: (short) design.ItemGrade,
                CurrencyType: (MeretMarketCurrencyType) design.PriceType,
                CreatePrice: ClientTableRows.CreatePrice(design, Constant.BlueprintId),
                MarketMinPrice: design.MarketMinPrice,
                MarketMaxPrice: design.MarketMaxPrice,
                Visible: design.Visible);
        }
        Console.WriteLine(ClientTableRows.Compare(client, results, ("itemGrade", entry => entry.ItemRarity),
                ("priceType", entry => entry.CurrencyType), ("price", entry => entry.CreatePrice),
                ("marketMinPrice", entry => entry.MarketMinPrice), ("marketMaxPrice", entry => entry.MarketMaxPrice), ("visible", entry => entry.Visible))
            .Line("ugcdesign"));
        return new UgcDesignTable(client);
    }

    private LearningQuestTable ParseLearningQuestTable() {
        var results = new Dictionary<int, LearningQuestTable.Entry>();
        foreach ((int id, LearningQuest quest) in parser.ParseLearningQuest()) {
            results.Add(id, new LearningQuestTable.Entry(
                Category: quest.category,
                RequiredLevel: quest.reqLevel,
                QuestId: quest.reqQuest,
                RequiredMapId: quest.reqField,
                GoToMapId: quest.gotoField,
                GoToPortalId: quest.gotoPortal));
        }
        return new LearningQuestTable(results);
    }

    private PrestigeLevelAbilityTable ParsePrestigeLevelAbilityTable() {
        var results = new Dictionary<int, PrestigeLevelAbilityMetadata>();
        foreach ((int id, AdventureLevelAbility ability) in parser.ParseAdventureLevelAbility()) {
            results.Add(id, new PrestigeLevelAbilityMetadata(
                Id: id,
                RequiredLevel: ability.requireLevel,
                Interval: ability.interval,
                MaxCount: ability.maxCount,
                BuffId: ability.additionalEffectId,
                StartValue: ability.startValue,
                AddValue: ability.addValue));
        }
        return new PrestigeLevelAbilityTable(results);
    }

    private PrestigeLevelRewardTable ParsePrestigeLevelRewardTable() {
        var results = new Dictionary<int, PrestigeLevelRewardMetadata>();
        foreach ((int id, AdventureLevelReward reward) in parser.ParseAdventureLevelReward()) {
            results.Add(id, new PrestigeLevelRewardMetadata(
                Id: reward.id,
                Level: reward.level,
                Type: Enum.TryParse(reward.type, out PrestigeAwardType type) ? type : PrestigeAwardType.none,
                Rarity: reward.rank,
                Value: reward.value
                ));
        }
        return new PrestigeLevelRewardTable(results);
    }

    private PrestigeMissionTable ParsePrestigeMissionTable() {
        var results = new Dictionary<int, PrestigeMissionMetadata>();
        foreach ((int id, AdventureLevelMission mission) in parser.ParseAdventureLevelMission()) {
            results.Add(id, new PrestigeMissionMetadata(
                Id: mission.missionId,
                Count: mission.missionCount,
                Item: new ItemComponent(
                    ItemId: mission.itemId,
                    Rarity: mission.itemRank,
                    mission.itemCount,
                    Tag: ItemTag.None)));
        }
        return new PrestigeMissionTable(results);
    }

    private BlackMarketTable ParseBlackMarketTable() {
        var results = new Dictionary<int, string[]>();
        (int id, BlackMarketCategory blackMarket) category = parser.ParseBlackMarketCategory();
        foreach (BlackMarketCategory.BlackMarketTab item in category.blackMarket.tab) {
            ParseBlackMarketTab(item, results);
        }

        return new BlackMarketTable(results);
    }

    private void ParseBlackMarketTab(BlackMarketCategory.BlackMarketTab tab, Dictionary<int, string[]> results) {
        results.Add(tab.id, tab.category);
        if (tab.tab.Count > 0) {
            foreach (BlackMarketCategory.BlackMarketTab subTab in tab.tab) {
                ParseBlackMarketTab(subTab, results);
            }
        }
    }

    private ChangeJobTable ParseChangeJobTable() {
        var results = new Dictionary<Job, ChangeJobMetadata>();
        foreach ((int jobId, ChangeJob job) in parser.ParseChangeJob()) {
            results.Add((Job) jobId, new ChangeJobMetadata(
                Job: (Job) job.subJobCode,
                ChangeJob: (Job) job.changeSubJobCode,
                StartQuestId: job.startquestid,
                EndQuestId: job.endquestid
            ));
        }
        return new ChangeJobTable(results);
    }

    // A skillPoint reward value is "amount,rank" or "amount" alone (the KR client's chapterbook.xml has both). The
    // client reads it as an int list (CChapterBookData::Read): the amount is the first value, the rank the second when
    // there is one (0 or 1), else the first rank, which is rank 0 here.
    public static ChapterBookTable.Entry.SkillPoint ChapterBookSkillPoint(string[] rewardValue) {
        return new ChapterBookTable.Entry.SkillPoint(
            Amount: int.Parse(rewardValue[0]),
            Rank: rewardValue.Length > 1 ? short.Parse(rewardValue[1]) : (short) 0);
    }

    // An item reward: "id,rarity,amount" (CChapterBookData::Read @0x1401d8bc0 gives the text to ItemEntity::vfunc_1
    // @0x14026ad60); a missing rarity or amount stays 1 (ItemEntity ctor @0x14026ab50).
    public static ItemComponent ChapterBookItem(string[] rewardValue) {
        return new ItemComponent(
            ItemId: int.Parse(rewardValue[0]),
            Rarity: rewardValue.Length > 1 ? int.Parse(rewardValue[1]) : 1,
            Amount: rewardValue.Length > 2 ? int.Parse(rewardValue[2]) : 1,
            Tag: ItemTag.None);
    }

    private ChapterBookTable ParseChapterBookTable() {
        var results = new Dictionary<int, ChapterBookTable.Entry>();
        ChapterBookRoot bookRoot = ClientListedRows.Read<ChapterBookRoot>(xmlReader, playedReader, "chapterbook.xml", "chapterbook", "id", true, out ClientListedRows.Counts? bookCounts);
        ReportClientListed("chapterbook.xml", bookCounts);
        foreach (ChapterBook book in bookRoot.chapterbook) {
            int id = book.id;
            var items = new List<ItemComponent>();
            var skillpoints = new List<ChapterBookTable.Entry.SkillPoint>();
            int statPoints = 0;
            switch (book.rewardType1) {
                case QuestRewardType.skillPoint:
                    skillpoints.Add(ParseSkillPoint(book.rewardValue1));
                    break;
                case QuestRewardType.item:
                    items.Add(ParseItem(book.rewardValue1));
                    break;
                case QuestRewardType.statPoint:
                    statPoints += int.Parse(book.rewardValue1[0]);
                    break;
                default:
                    break;
            }

            switch (book.rewardType2) {
                case QuestRewardType.skillPoint:
                    skillpoints.Add(ParseSkillPoint(book.rewardValue2));
                    break;
                case QuestRewardType.item:
                    items.Add(ParseItem(book.rewardValue2));
                    break;
                case QuestRewardType.statPoint:
                    statPoints += int.Parse(book.rewardValue2[0]);
                    break;
                default:
                    break;
            }
            results.Add(id, new ChapterBookTable.Entry(
                Id: id,
                BeginQuestId: book.prologue,
                EndQuestId: book.epilogue,
                SkillPoints: skillpoints.ToArray(),
                StatPoints: statPoints,
                Items: items.ToArray()));
        }

        return new ChapterBookTable(results);

        ChapterBookTable.Entry.SkillPoint ParseSkillPoint(string[] rewardValue) => ChapterBookSkillPoint(rewardValue);

        ItemComponent ParseItem(string[] rewardValue) => ChapterBookItem(rewardValue);
    }

    // Read as XML, as CFieldMissionTable::Load reads it (commonfiles/fieldmissiontable.cpp): the parser drops the
    // subJobLevel of a skillPoint round and leaves out a round of any other type, which the client still keeps as a
    // round with no reward (GetNextRound walks every row), so the claim of the round after it was refused for good.
    private FieldMissionTable ParseFieldMissionTable() {
        // The pack's region folder, as the parser reads it (PackTables.Locale: LOCALE's own, else the pack's one).
        string path = $"table/{PackTables.Locale.ToLowerInvariant()}/fieldmission.xml";
        return new FieldMissionTable(ReadFieldMissions(xmlReader.GetXmlDocument(xmlReader.GetEntry(path))));
    }

    // Each <round>: mission (the round, a later row of the same round replaces it), type item / statPoint /
    // skillPoint (any case; anything else is a round with no reward) and value: "id,rarity,amount" for an item, else
    // the points. A skillPoint round's subJobLevel 1 gives awakening points, anything else base job points (the
    // client's reward starts at the base job and only 0 and 1 change it). Numbers are read as the client reads them:
    // an int attribute by sscanf %d (QueryIntAttribute), the item value split on ',' with empty tokens skipped and
    // each token by _wtoi (ItemEntity::vfunc_1 @0x14026ad60, FUN_140274fc0 @0x140274fc0): the first three tokens give
    // id, rarity and amount, a missing rarity or amount stays 1 (ItemEntity ctor @0x14026ab50).
    public static Dictionary<int, FieldMissionTable.Entry> ReadFieldMissions(XmlDocument document) {
        var results = new Dictionary<int, FieldMissionTable.Entry>();
        XmlNodeList? nodes = document.SelectNodes("/ms2/round");
        if (nodes == null) {
            return results;
        }

        foreach (XmlElement node in nodes.OfType<XmlElement>()) {
            int mission = LeadingInt(node.GetAttribute("mission"));
            string type = node.GetAttribute("type");
            string value = node.GetAttribute("value");
            ItemComponent? item = null;
            int statPoints = 0;
            int skillPoints = 0;
            short skillRank = 0;
            if (type.Equals("item", StringComparison.OrdinalIgnoreCase)) {
                string[] parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0) {
                    item = new ItemComponent(ItemId: LeadingInt(parts[0]), Rarity: parts.Length > 1 ? LeadingInt(parts[1]) : 1,
                        Amount: parts.Length > 2 ? LeadingInt(parts[2]) : 1, Tag: ItemTag.None);
                }
            } else if (type.Equals("statPoint", StringComparison.OrdinalIgnoreCase)) {
                statPoints = LeadingInt(value);
            } else if (type.Equals("skillPoint", StringComparison.OrdinalIgnoreCase)) {
                skillPoints = LeadingInt(value);
                skillRank = (short) (LeadingInt(node.GetAttribute("subJobLevel")) == 1 ? 1 : 0);
            }
            results[mission] = new FieldMissionTable.Entry(mission, item, statPoints, skillPoints, skillRank);
        }
        return results;
    }

    // sscanf %d / _wtoi: leading white space, an optional sign, then the digits up to the first other character
    // ("3abc" and "3.5" are 3); no digit is 0. An out of range value is clamped.
    public static int LeadingInt(string? text) {
        if (text == null) {
            return 0;
        }
        int i = 0;
        while (i < text.Length && char.IsWhiteSpace(text[i])) {
            i++;
        }
        bool negative = false;
        if (i < text.Length && (text[i] == '+' || text[i] == '-')) {
            negative = text[i] == '-';
            i++;
        }
        long value = 0;
        for (; i < text.Length && text[i] >= '0' && text[i] <= '9'; i++) {
            value = Math.Min(value * 10 + (text[i] - '0'), (long) int.MaxValue + 1);
        }
        value = negative ? -value : value;
        return (int) Math.Clamp(value, int.MinValue, int.MaxValue);
    }

    private WorldMapTable ParseWorldMapTable() {
        var mapList = new List<WorldMapTable.Map>();
        ClientTables.RowPick pick = ClientTableFiles.RowPick();
        foreach (XElement map in WorldMapEnvironment(tables.Document("newworldmap.xml"), pick)?.Elements("map") ?? []) {
            if (!pick.Available(map) || !Attribute(map, "public", out int isPublic) || isPublic == 0 || !Attribute(map, "code", out int code)) {
                continue;
            }
            Attribute(map, "x", out int x);
            Attribute(map, "y", out int y);
            Attribute(map, "z", out int z);
            Attribute(map, "size", out int size);
            mapList.Add(new WorldMapTable.Map(code, (sbyte) x, (sbyte) y, (sbyte) z, (byte) size));
        }

        if (mapList.Count == 0) {
            throw new InvalidOperationException("No maps ingested for WorldMapTable");
        }
        return new WorldMapTable(mapList);

        static bool Attribute(XElement map, string name, out int value) =>
            int.TryParse((string?) map.Attribute(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    // The one <environment> whose maps the client's world map draws: of those its locale and features leave, the one its
    // feature pick keeps (WorldMapManager::LoadWorldMapFiles, worldmapmanager.cpp:409, FUN_14028f8d0, commonutil.cpp:1064).
    public static XElement? WorldMapEnvironment(XmlDocument document, ClientTables.RowPick pick) {
        XElement? picked = null;
        foreach (XElement environment in XElement.Parse(document.OuterXml).Elements("environment")) {
            if (pick.Available(environment)) {
                picked = picked == null ? environment : pick.Select(picked, environment);
            }
        }
        return picked;
    }

    // The NA Maple Survival tables (table/na in the server's Xml), read as the restored client reads its copies.
    // With the played pack's SurvivalContents01 off none is read. SurvivalContents03 picks the reward mode as the GMS
    // table load does (0x628e40, feature 0xaf): on, the pass tables and not survivallevelreward; off, the level rewards
    // and not the pass tables (SurvivalRules.Feature, PassFeature).
    private MapleSurvivalTable ParseMapleSurvivalTable() {
        bool on = FeatureLocaleFilter.FeatureEnabled(Maple2.Model.Game.Pvp.SurvivalRules.Feature);
        bool passOn = on && FeatureLocaleFilter.FeatureEnabled(Maple2.Model.Game.Pvp.SurvivalRules.PassFeature);
        Console.WriteLine($"maple survival: tables {(on ? "on" : "off")}, rewards {(passOn ? "pass" : "level")}");
        IEnumerable<XmlElement> Rows(string file, string node) {
            if (!on || (!passOn && file.StartsWith("survivalpassreward")) || (passOn && file == "survivallevelreward.xml")) {
                return [];
            }
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = xmlReader.Files.FirstOrDefault(f => f.Name == $"table/na/{file}");
            if (entry == null) {
                Console.WriteLine($"maple survival: table/na/{file} not found");
                return [];
            }
            // Each row as the client's IsElementAvailable keeps it: its feature on and its locale the played one.
            return xmlReader.GetXmlDocument(entry).SelectNodes($"ms2/{node}")!.OfType<XmlElement>()
                .Where(row => FeatureLocaleFilter.FeatureEnabled(row.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(row.GetAttribute("locale")))
                .ToList();
        }
        static int Int(XmlElement row, string name) => int.TryParse(row.GetAttribute(name), out int value) ? value : 0;
        static int[] Ints(XmlElement row, string name) => row.GetAttribute(name).Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(value => int.TryParse(value, out int result) ? result : 0).ToArray();
        static DateTime Time(string value, DateTime fallback) =>
            DateTime.TryParseExact(value, "yyyy-MM-dd-HH-mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time) ? time : fallback;

        var periods = new Dictionary<int, MapleSurvivalTable.Period>();
        foreach (XmlElement row in Rows("maplesurvivalopenperiod.xml", "period")) {
            periods[Int(row, "id")] = new MapleSurvivalTable.Period(Int(row, "id"), Int(row, "survivalRewardID"),
                Time(row.GetAttribute("startTime"), DateTime.MinValue), Time(row.GetAttribute("endTime"), DateTime.MaxValue), Int(row, "passPrice"));
        }
        var levelExp = new Dictionary<int, long>();
        foreach (XmlElement row in Rows("survivallevel.xml", "survivalLevelExp")) {
            levelExp[Int(row, "level")] = long.TryParse(row.GetAttribute("reqExp"), out long exp) ? exp : 0;
        }
        var levelRewards = new Dictionary<int, IReadOnlyList<MapleSurvivalTable.Reward>>();
        foreach (XmlElement row in Rows("survivallevelreward.xml", "survivalLevelReward")) {
            var rewards = new List<MapleSurvivalTable.Reward>();
            for (int i = 1; i <= 3; i++) {
                if (Int(row, $"rewardItemID{i}") is int id and > 0) {
                    rewards.Add(new MapleSurvivalTable.Reward("item", [id], [Int(row, $"rewardItemRank{i}")], [Int(row, $"rewardItemCount{i}")]));
                }
            }
            levelRewards[Int(row, "level")] = rewards;
        }
        // Pass rewards naming an item the played client has as another item are left out (SurvivalPassRewards).
        Func<int, bool> reused = _ => false;
        if (passOn && playedReader != null) {
            Func<XmlElement, bool> available = node =>
                FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
            Dictionary<int, string> played = PlayedItemIndex.Of(playedReader).Functions;
            Dictionary<string, Maple2.File.IO.Crypto.Common.PackFileEntry> serverItems = xmlReader.Files
                .Where(file => file.Name.StartsWith("item/", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(file => file.Name.ToLowerInvariant(), file => file);
            // Each server item file is read once, however many rewards name it.
            var serverFunctions = new Dictionary<int, string?>();
            string? Server(int id) {
                if (!serverFunctions.TryGetValue(id, out string? name)) {
                    serverFunctions[id] = name = serverItems.TryGetValue(SurvivalPassRewards.ServerItemFile(id), out var entry)
                        ? SurvivalPassRewards.FunctionName(xmlReader.GetXmlDocument(entry).DocumentElement!, available) : null;
                }
                return name;
            }
            reused = id => SurvivalPassRewards.Reused(id, played, Server);
        }
        int droppedRewards = 0;
        var table = new MapleSurvivalTable(periods, levelExp, levelRewards, Pass("survivalpassreward.xml"), Pass("survivalpassreward_paid.xml"));
        Console.WriteLine($"maple survival: {droppedRewards} pass rewards left out (the played client has the item as another item)");
        return table;

        IReadOnlyDictionary<int, IReadOnlyDictionary<int, IReadOnlyList<MapleSurvivalTable.Reward>>> Pass(string file) {
            var results = new Dictionary<int, Dictionary<int, IReadOnlyList<MapleSurvivalTable.Reward>>>();
            foreach (XmlElement row in Rows(file, "survivalPassReward")) {
                var rewards = new List<MapleSurvivalTable.Reward>();
                for (int i = 1; i <= 2; i++) {
                    string type = row.GetAttribute($"type{i}");
                    if (type.Length > 0) {
                        rewards.Add(new MapleSurvivalTable.Reward(type, Ints(row, $"id{i}"), Ints(row, $"value{i}"), Ints(row, $"count{i}")));
                    }
                }
                rewards = SurvivalPassRewards.Keep(rewards, reused, ref droppedRewards);
                if (!results.TryGetValue(Int(row, "id"), out Dictionary<int, IReadOnlyList<MapleSurvivalTable.Reward>>? levels)) {
                    results[Int(row, "id")] = levels = new Dictionary<int, IReadOnlyList<MapleSurvivalTable.Reward>>();
                }
                levels[Int(row, "level")] = rewards;
            }
            Console.WriteLine($"maple survival: {file} {results.Sum(entry => entry.Value.Count)} rows");
            return results.ToDictionary(entry => entry.Key, entry => (IReadOnlyDictionary<int, IReadOnlyList<MapleSurvivalTable.Reward>>) entry.Value);
        }
    }

    // The skins the played client knows when it has the table: table/na, then table, as the restored client loads
    // it (maplesurvival.cpp ForEachRow), each row kept as its IsElementAvailable keeps it (feature on, locale the
    // played one). An operator's own copy comes in through MS2_PLAYED_CLIENT_OVERLAY. Before, the server pack's rows
    // were read with the played client's features, so a KR ingest (SurvivalContents03 off) kept none and every skin
    // item was refused. Without a played client, or one without the table, the server pack's rows as before.
    private SurvivalSkinInfoTable ParseSurvivalSkinTable() {
        var results = new Dictionary<int, MedalType>();
        Maple2.File.IO.Crypto.Common.PackFileEntry? played = playedReader == null ? null
            : new[] { "table/na/maplesurvivalskininfo.xml", "table/maplesurvivalskininfo.xml" }
                .Select(path => playedReader.Files.FirstOrDefault(file => file.Name.Equals(path, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(entry => entry != null);
        if (played != null) {
            Dictionary<int, MedalType> skins = PlayedSurvivalSkins(playedReader!.GetXmlDocument(played));
            Console.WriteLine($"survival skins: {skins.Count} from the played client's {played.Name}");
            return new SurvivalSkinInfoTable(skins);
        }
        foreach ((int id, MapleSurvivalSkinInfo skin) in parser.ParseMapleSurvivalSkinInfo()) {
            MedalType type = skin.type switch {
                SurvivalSkinType.gliding => MedalType.Gliding,
                SurvivalSkinType.riding => MedalType.Riding,
                SurvivalSkinType.effectTail => MedalType.Tail,
                _ => throw new InvalidOperationException("Unknown SurvivalSkinType"),
            };
            results.Add(id, type);
        }

        return new SurvivalSkinInfoTable(results);
    }

    // The played client's skin rows (<skinInfo id type .../>) it keeps, by id; a type no medal slot takes is left out.
    public static Dictionary<int, MedalType> PlayedSurvivalSkins(XmlDocument table) {
        var results = new Dictionary<int, MedalType>();
        foreach (XmlElement row in table.SelectNodes("ms2/skinInfo")!.OfType<XmlElement>()) {
            if (!FeatureLocaleFilter.FeatureEnabled(row.GetAttribute("feature")) || !FeatureLocaleFilter.HasLocale(row.GetAttribute("locale"))) {
                continue;
            }
            MedalType? type = row.GetAttribute("type") switch {
                "effectTail" => MedalType.Tail,
                "riding" => MedalType.Riding,
                "gliding" => MedalType.Gliding,
                _ => null,
            };
            if (type != null && int.TryParse(row.GetAttribute("id"), out int id)) {
                results[id] = type.Value;
            }
        }
        return results;
    }

    private BannerTable ParseBanner() {
        List<BannerTable.Entry> results = [];
        foreach ((int id, Banner banner) in parser.ParseBanner()) {
            results.Add(new BannerTable.Entry(
                Id: id,
                MapId: banner.field,
                Price: banner.price.ToList()
                ));
        }
        return new BannerTable(results);
    }

    private MasteryUgcHousingTable ParseMasteryUgcHousingTable() {
        var results = new Dictionary<int, MasteryUgcHousingTable.Entry>();
        foreach ((int id, MasteryUgcHousing ugcHousing) in parser.ParseMasteryUgcHousing()) {
            results.Add(id, new MasteryUgcHousingTable.Entry(
                Level: ugcHousing.grade,
                Exp: ugcHousing.value,
                RewardJobItemId: ugcHousing.rewardJobItemID));
        }
        return new MasteryUgcHousingTable(results);
    }

    private UgcHousingPointRewardTable ParseUgcHousingPointRewardTable() {
        var results = new Dictionary<int, UgcHousingPointRewardTable.Entry>();
        foreach ((int id, UgcHousingPointReward ugcHousing) in parser.ParseUgcHousingPointReward()) {
            results.Add(id, new UgcHousingPointRewardTable.Entry(
                DecorationScore: ugcHousing.housingPoint,
                IndividualDropBoxId: ugcHousing.individualDropBoxId));
        }
        return new UgcHousingPointRewardTable(results);
    }

    private WeddingTable ParseWeddingTable() {
        var rewardsResults = new Dictionary<MarriageExpType, WeddingReward>();
        foreach ((WeddingRewardType type, Parser.Xml.Table.WeddingReward reward) in parser.ParseWeddingReward()) {
            if (WeddingRewardMapping.Type(type) is not MarriageExpType expType) {
                continue;
            }
            rewardsResults[expType] = new WeddingReward(
                Type: expType,
                Amount: reward.rewardExp,
                Limit: WeddingRewardMapping.Limit(reward.rewardLimit));
        }

        var packageResults = new Dictionary<int, WeddingPackage>();
        foreach ((int id, Parser.Xml.Table.WeddingPackage package) in parser.ParseWeddingPackage()) {
            var hallDataDic = new Dictionary<int, WeddingPackage.HallData>();
            foreach (WeddingHall hall in package.weddingHall) {
                List<WeddingPackage.HallData.Item> hallItems = [];
                foreach (WeddingItem item in hall.weddingItem) {
                    hallItems.Add(new WeddingPackage.HallData.Item(
                        ItemId: item.itemID,
                        Amount: item.count,
                        Rarity: item.grade,
                        NightOnly: item.nightReward));
                }

                List<WeddingPackage.HallData.Item> completeHallItems = [];
                foreach (WeddingItem item in hall.weddingCompleteItem) {
                    completeHallItems.Add(new WeddingPackage.HallData.Item(
                        ItemId: item.itemID,
                        Amount: item.count,
                        Rarity: item.grade,
                        NightOnly: item.nightReward));
                }

                hallDataDic.Add(hall.id, new WeddingPackage.HallData(
                    Id: hall.id,
                    MapId: hall.fieldID,
                    NightMapId: hall.nightFieldID,
                    Tier: hall.grade,
                    MeretCost: hall.merat,
                    Items: hallItems,
                    CompleteItems: completeHallItems));
            }
            packageResults.Add(id, new WeddingPackage(
                Id: id,
                PlannerId: package.planner,
                Halls: hallDataDic));
        }
        var skillResults = new Dictionary<int, WeddingSkill>();
        foreach ((int id, Parser.Xml.Table.WeddingSkill skill) in parser.ParseWeddingSkill()) {
            // Client ParseWeddingSkillType: "item" is 1, anything else 0 (passive).
            WeddingSkillType type = skill.type == Parser.Enum.WeddingSkillType.item ? WeddingSkillType.Item : WeddingSkillType.Passive;
            skillResults[id] = new WeddingSkill(
                Id: id,
                Type: type,
                RequireGrade: skill.requireGrade,
                ItemId: skill.itemID,
                ItemRarity: skill.grade,
                ItemAmount: skill.count,
                AdditionalEffectId: skill.additionalEffectID);
        }

        var gradeResults = new Dictionary<int, long>();
        foreach ((int grade, Parser.Xml.Table.WeddingExp exp) in parser.ParseWeddingExp()) {
            gradeResults[grade] = exp.value;
        }
        return new WeddingTable(rewardsResults, packageResults, skillResults, gradeResults);
    }

    // The ingest log line for a table whose ids the played client lists (ClientListedRows).
    private static void ReportClientListed(string name, ClientListedRows.Counts? counts) {
        if (counts == null) {
            return;
        }
        Console.WriteLine($"{name}: {counts.Ids} ids; {counts.Kept} kept for {FeatureLocaleFilter.Locale}, {counts.Added} added from the {PackTables.Locale} rows the played client lists, {counts.Dropped} dropped" +
                          (counts.ClientOnlyIds.Count == 0 ? "" : $"; {counts.ClientOnlyIds.Count} added from the client's rows alone: {string.Join(", ", counts.ClientOnlyIds)}") +
                          (counts.Changed.Count == 0 ? "" : $"; kept rows given the client's values: {string.Join(", ", counts.Changed)}") +
                          (counts.PackValues.Count == 0 ? "" : $"; {PackTables.Locale} value kept where the client's does not read: {string.Join(", ", counts.PackValues)}"));
    }

    private DungeonRoomTable ParseDungeonRoom() {
        // The played client's own room table says which rooms limit entry (PlayedClientRooms).
        // Its coupon table and room rows give the extra reward tickets.
        HashSet<int> playedLimitEnter = [];
        Dictionary<int, DungeonExtraRewardTicket> playedTickets = [];
        Dictionary<int, int[]>? playedHelperBoxes = null;
        Dictionary<int, PlayedRoomRules> playedRules = [];
        System.Xml.XmlDocument? roomTable = ClientListedRows.PlayedTable(playedReader, FeatureLocaleFilter.Locale, PlayedClientRooms.RoomTable);
        if (roomTable != null) {
            Func<System.Xml.XmlElement, bool> available = node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
            playedLimitEnter = PlayedClientRooms.LimitEnter(roomTable, available);
            playedHelperBoxes = PlayedClientRooms.HelperRewardDropBoxes(roomTable, available);
            playedRules = PlayedClientRooms.Rules(roomTable, available, (a, b) => Utils.PlayedNpcStats.SelectFeatureElement(a, b,
                feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale));
            System.Xml.XmlDocument? couponTable = ClientListedRows.PlayedTable(playedReader, FeatureLocaleFilter.Locale, PlayedClientRooms.CouponTable);
            if (couponTable != null) {
                playedTickets = PlayedClientRooms.ExtraRewardTickets(roomTable, PlayedClientRooms.Coupons(couponTable, available), available);
            }
        }
        var dungeons = new Dictionary<int, DungeonRoomMetadata>();
        DungeonRoomRoot roomRoot = ClientListedRows.Read<DungeonRoomRoot>(xmlReader, playedReader, "dungeonroom.xml", "dungeonRoom", "dungeonRoomID", false, out ClientListedRows.Counts? roomCounts);
        ReportClientListed("dungeonroom.xml", roomCounts);
        foreach (DungeonRoom dungeon in roomRoot.dungeonRoom) {
            int id = dungeon.dungeonRoomID;
            // The rules the played client tests and shows come from its own row when it has the room (PlayedRoomRules).
            PlayedRoomRules rules = playedRules.GetValueOrDefault(id) ?? new PlayedRoomRules(
                RewardCount: dungeon.rewardCount,
                CooldownValue: dungeon.cooldownValue,
                MinUserCount: dungeon.minUserCount,
                MaxUserCount: dungeon.maxUserCount,
                GearScore: dungeon.gearScore,
                MinLevel: dungeon.limitPlayerLevel,
                PartyOnly: dungeon.isPartyOnly,
                DisableMesoRevival: dungeon.limitMesoRevival,
                DisableMeretRevival: dungeon.limitMeratRevival,
                MaxRevivalCount: dungeon.defaultRevivalLimitCount,
                DurationTick: dungeon.durationTick);
            // The reward values the client reads from its own row (PlayedRoomReward), else the server's row.
            PlayedRoomReward reward = rules.Reward ?? new PlayedRoomReward(
                SubRewardCount: dungeon.subRewardCount,
                AccountWide: dungeon.isAccountReward,
                UnionRewardId: dungeon.unionRewardID,
                Exp: dungeon.rewardExp,
                ExpRate: dungeon.rewardExpRate,
                Meso: dungeon.rewardMeso,
                ScoreBonusId: dungeon.scoreBonusId,
                SeasonRankRewardId: dungeon.seasonRankRewardID);
            dungeons.Add(id, new DungeonRoomMetadata(
                Id: dungeon.dungeonRoomID,
                Level: dungeon.dungeonLevel,
                PlayType: (DungeonPlayType) dungeon.playType,
                GroupType: (DungeonGroupType) dungeon.groupType,
                // The Korean client ignores cooldownType; the global one reads it, so a weekly room without a day has no
                // period of its own there (the raids, which count on their union room).
                CooldownType: rules.CooldownType ?? DungeonRoomRules.CooldownType(rules.CooldownValue),
                CooldownValue: rules.CooldownValue, // a day number, Sunday 1
                DurationTick: rules.DurationTick,
                LobbyFieldId: dungeon.lobbyFieldID,
                FieldIds: dungeon.fieldIDs,
                Reward: new DungeonRoomRewardMetadata(
                    AccountWide: reward.AccountWide,
                    Count: rules.RewardCount,
                    SubRewardCount: reward.SubRewardCount,
                    Exp: reward.Exp,
                    ExpRate: reward.ExpRate,
                    Meso: reward.Meso,
                    // rewardLimitedDropBoxIds2 follows, as in the client's reward list (PlayedClientRooms.Rules).
                    LimitedDropBoxIds: PlayedClientRooms.LimitedDropBoxIds(dungeon.rewardLimitedDropBoxIds, rules.LimitedDropBoxIds2),
                    UnlimitedDropBoxIds: dungeon.rewardUnlimitedDropBoxIds,
                    UnionRewardId: reward.UnionRewardId,
                    SeasonRankRewardId: reward.SeasonRankRewardId,
                    ScoreBonusId: reward.ScoreBonusId),
                Limit: new DungeonRoomLimitMetadata(
                    MinUserCount: rules.MinUserCount,
                    MaxUserCount: rules.MaxUserCount,
                    GearScore: rules.GearScore,
                    MinLevel: rules.MinLevel,
                    RequiredAchievementId: dungeon.limitAchieveID,
                    VipOnly: dungeon.limitVIP,
                    DayOfWeeks: ParsedDays.Read(dungeon.limitDayOfWeeks, $"dungeonroom.xml {id}").Select(ParsedDays.Of).ToArray(),
                    ClearDungeonIds: dungeon.limitClearDungeon,
                    Buffs: dungeon.limitAdditionalEffects,
                    DisableMeretRevival: rules.DisableMeretRevival,
                    EquippedRecommendedWeapon: dungeon.limitRecommendWeapon,
                    PartyOnly: rules.PartyOnly,
                    ChangeMaxUsers: dungeon.isChangeMaxUser,
                    DisableMesoRevival: rules.DisableMesoRevival,
                    MaxRevivalCount: rules.MaxRevivalCount,
                    IsLimitTime: dungeon.isLimitTime,
                    OpenPeriodTag: dungeon.openPeriodTag?.Trim() ?? "",
                    OpenPeriodDate: DungeonRoomRules.ParseOpenPeriodDate(dungeon.openPeriodDate)),
                PlayerCountFactorId: dungeon.playerCountFactorID,
                CustomMonsterLevel: dungeon.customMonsterLevel,
                HelperRequireClearCount: dungeon.dungeonHelperRequireClearCount,
                DisabledFindHelper: dungeon.isDisableFindHelper,
                RankTableId: dungeon.rankTableID,
                RoundId: dungeon.roundID,
                LeaveAfterCloseReward: dungeon.isLeaveAfterCloseReward,
                PartyMissions: dungeon.partyMissions,
                UserMissions: dungeon.userMissions,
                MoveToBackupField: dungeon.isMoveOutToBackupField,
                TimerType: (Maple2.Model.Enum.DungeonTimerType) dungeon.timerType,
                IsExpireTimeOut: dungeon.isExpireTimeOut,
                BossRanking: dungeon.BossRanking,
                LimitEnter: playedLimitEnter.Contains(dungeon.dungeonRoomID),
                ExtraRewardTicket: playedTickets.GetValueOrDefault(dungeon.dungeonRoomID),
                // The played client's row when it has one (the server's NA rows set no box), else the server's.
                HelperRewardDropBoxIds: playedHelperBoxes?.GetValueOrDefault(dungeon.dungeonRoomID) ?? dungeon.findHelperRewardDropBoxIds ?? [],
                // The played client's row when it has one, as its room dialog reads it, else the server's.
                UseRandomMatch: playedRules.TryGetValue(id, out PlayedRoomRules? played) ? played.UseRandomMatch : dungeon.isUseRandomMatch
                ));
        }

        return new DungeonRoomTable(dungeons);
    }

    private DungeonRankRewardTable ParseDungeonRankReward() {
        var results = new Dictionary<int, DungeonRankRewardTable.Entry>();
        foreach ((int id, DungeonRankReward reward) in parser.ParseDungeonRankReward()) {
            List<DungeonRankRewardTable.Entry.Item> rewards = [];
            foreach (DungeonRankRewardEntry item in reward.v) {
                rewards.Add(new DungeonRankRewardTable.Entry.Item(
                    Rank: item.rank,
                    ItemId: item.itemID,
                    SystemMailId: item.systemMailID));
            }

            results.Add(id, new DungeonRankRewardTable.Entry(
                Id: id,
                Items: rewards.ToArray()));
        }

        // The rows of the played client's own table, which its room window shows (DungeonRankRewards).
        Maple2.File.IO.Crypto.Common.PackFileEntry? entry = playedReader?.Files.FirstOrDefault(file =>
            file.Name.Equals(DungeonRankRewards.Table, StringComparison.OrdinalIgnoreCase));
        if (playedReader != null && entry != null) {
            Dictionary<int, DungeonRankRewardTable.Entry> played = DungeonRankRewards.Read(playedReader.GetXmlDocument(entry),
                row => FeatureLocaleFilter.FeatureEnabled(row.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(row.GetAttribute("locale")),
                (a, b) => PlayedNpcStats.SelectFeatureElement(a, b, feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale));
            int added = played.Keys.Count(id => !results.ContainsKey(id));
            // By rank: the played items come out sorted by rank, the pack's in document order.
            static IEnumerable<DungeonRankRewardTable.Entry.Item> ByRank(DungeonRankRewardTable.Entry entry) =>
                entry.Items.OrderBy(item => item.Rank).ThenBy(item => item.ItemId).ThenBy(item => item.SystemMailId);
            int changed = played.Count(row => results.TryGetValue(row.Key, out DungeonRankRewardTable.Entry? pack) && !ByRank(pack).SequenceEqual(ByRank(row.Value)));
            foreach ((int id, DungeonRankRewardTable.Entry row) in played) {
                results[id] = row;
            }
            Console.WriteLine($"dungeon rank rewards: {played.Count} rows from the played client's table, {added} added, {changed} changed");
        }

        return new DungeonRankRewardTable(results);
    }

    private DungeonConfigTable ParseDungeonConfigTable() {
        var missionRankResults = new Dictionary<int, DungeonMissionRankMetadata>();
        foreach (DungeonConfig config in tables.Parser("dungeonconfig.xml").ParseDungeonConfig()) {
            MissionRank missionRank = config.MissionRank.First();
            foreach (MissionRankGroup group in missionRank.group) {
                var scores = new List<DungeonMissionRankMetadata.Score>();
                for (int i = 0; i < group.rank.Count; i++) {
                    scores.Add(new DungeonMissionRankMetadata.Score(
                        Grade: (DungeonMissionRank) (i + 1), // Ranking start at C
                        Value: group.rank[i].score));
                }
                missionRankResults.Add(group.id, new DungeonMissionRankMetadata(
                    Id: group.id,
                    Description: group.desc,
                    MaxScore: group.maxScore,
                    Scores: scores.ToArray()));
            }
            break; // Break because there should only be one entry.
        }

        var unitedWeeklyResults = new Dictionary<int, int>();
        UnitedWeeklyReward reward = tables.Parser("dungeonconfig.xml").ParseUnitedWeeklyReward().First();
        foreach (UnitedWeeklyRewardEntry item in reward.v) {
            unitedWeeklyResults.Add(item.rewardCount, item.rewardID);
        }

        return new DungeonConfigTable(unitedWeeklyResults, missionRankResults);
    }

    private DungeonRoundDataTable ParseDungeonRoundDataTable() {
        var results = new Dictionary<int, DungeonRoundMetadata[]>();
        foreach ((int id, DungeonRoundGroup group) in parser.ParseDungeonRoundData()) {
            results[id] = group.v.Select(round => new DungeonRoundMetadata(RewardId: round.rewardID, GearScore: round.gearScore)).ToArray();
        }

        return new DungeonRoundDataTable(results);
    }

    private DungeonMissionTable ParseDungeonMissionTable() {
        var results = new Dictionary<int, DungeonMissionMetadata>();
        // value1 as the client reads it, whole numbers; the parser's floats are kept only where the row has none.
        Dictionary<int, long[]> exact = DungeonMissionValues.Value1(xmlReader.GetXmlDocument(xmlReader.GetEntry(PlayedClientMissions.MissionTable)));
        int moved = 0;
        foreach ((int id, DungeonMission mission) in parser.ParseDungeonMission()) {
            if (!Enum.TryParse(mission.type, out DungeonMissionType type)) {
                Console.WriteLine($"Unknown Mission type: {mission.type}");
                continue;
            }
            long[] value1 = Array.ConvertAll(mission.value1, element => (long) element);
            // The same row as the parser's: as many values, each the parser's float of it.
            if (exact.TryGetValue(id, out long[]? whole) && whole.Length == mission.value1.Length
                && whole.Select((value, i) => (float) value == mission.value1[i]).All(same => same)) {
                moved += value1.SequenceEqual(whole) ? 0 : 1;
                value1 = whole;
            }
            results.Add(id, new DungeonMissionMetadata(
                Id: id,
                Type: type,
                Value1: value1,
                Value2: mission.value2,
                MaxScore: (short) mission.maxScore,
                ApplyCount: (short) mission.applyCount,
                IsPenaltyType: mission.isPenaltyType));
        }

        Console.WriteLine($"dungeon missions: {moved} value1 lists read exact where a float moved them");

        // A played client of another version builds only the missions of its own table; an id it cannot
        // build stops its dungeon at room entry (PlayedClientMissions), so such ids are not kept.
        Maple2.File.IO.Crypto.Common.PackFileEntry? entry = playedReader?.Files.FirstOrDefault(file => file.Name == PlayedClientMissions.MissionTable);
        if (playedReader == null || entry == null) {
            return new DungeonMissionTable(results);
        }
        XmlDocument playedTable = playedReader.GetXmlDocument(entry);
        Func<XmlElement, bool> available = node => FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));
        HashSet<int> buildable = PlayedClientMissions.Buildable(playedTable, available);
        Dictionary<int, DungeonMissionMetadata> kept = PlayedClientMissions.Keep(results, buildable);
        Console.WriteLine($"dungeon missions: {results.Count - kept.Count} of {results.Count} not in the played client's mission table, dropped");
        // The played client's rows over the kept ones: the values it scores by, and the missions only its table has,
        // which its rooms name (DungeonMissionValues.Merge).
        Dictionary<int, DungeonMissionMetadata> playedRows = DungeonMissionValues.Rows(playedTable, available);
        (int added, int changed) = DungeonMissionValues.Merge(kept, playedRows);
        Console.WriteLine($"dungeon missions: {playedRows.Count} rows from the played client's table, {added} added, {changed} changed");
        return new DungeonMissionTable(kept);
    }

    private RewardContentTable ParseRewardContentTable() {
        var baseResults = new Dictionary<int, RewardContentTable.Base>();
        foreach ((int id, RewardContent rewardContent) in tables.Parser("rewardcontent.xml").ParseRewardContent()) {
            baseResults.Add(id, new RewardContentTable.Base(
                Id: id,
                ExpTableId: rewardContent.expTableID,
                MesoTableId: rewardContent.mesoTableID,
                ExpFactor: rewardContent.expFactor,
                MesoFactor: rewardContent.mesoFactor,
                ItemTableId: rewardContent.itemTableID,
                PrestigeExpTableId: rewardContent.adventureExpTableID));
        }

        var itemResults = new Dictionary<int, RewardContentTable.Item>();
        HashSet<int>? knownItems = PlayedItemIds();
        var rewardItemCount = new PlayedClientItems.Count();
        foreach ((int id, RewardContentItem content) in tables.Parser("rewardcontentitemtable.xml").ParseRewardContentItem()) {
            List<RewardContentTable.Item.Data> itemData = [];
            foreach (RewardContentValue value in content.v) {
                List<RewardItem> items = [];
                foreach (RewardContentItemEntry item in value.item) {
                    items.Add(new RewardItem(item.itemID, (short) item.grade, item.count));
                }
                itemData.Add(new RewardContentTable.Item.Data(
                    MinLevel: value.minLevel,
                    MaxLevel: value.maxLevel,
                    RewardItems: knownItems == null ? items.ToArray() : PlayedClientItems.Keep(items.ToArray(), knownItems, ref rewardItemCount)));
            }
            itemResults.Add(id, new RewardContentTable.Item(
                Id: id,
                ItemData: itemData.ToArray()));
        }
        if (knownItems != null) {
            Console.WriteLine($"rewardcontentitem: {rewardItemCount} (items not in the played client's item data)");
        }

        var mesoStaticResults = new Dictionary<int, long>();
        foreach ((int id, RewardContentMesoStatic reward) in tables.Parser("rewardcontentmesostatictable.xml").ParseRewardContentMesoStatic()) {
            mesoStaticResults.Add(id, reward.v.FirstOrDefault()?.meso ?? 0);
        }

        var mesoResults = new Dictionary<int, Dictionary<int, long>>();
        foreach ((int id, RewardContentMeso reward) in tables.Parser("rewardcontentmesotable.xml").ParseRewardContentMeso()) {
            var entries = new Dictionary<int, long>();
            foreach (RewardContentMesoValue value in reward.v) {
                entries.Add(value.level, value.meso);
            }

            mesoResults.Add(id, entries);
        }

        var expStaticResults = new Dictionary<int, long>();
        foreach ((int id, RewardContentExpStatic reward) in tables.Parser("rewardcontentexpstatictable.xml").ParseRewardContentExpStatic()) {
            expStaticResults.Add(id, reward.@base.FirstOrDefault()?.exp ?? 0);
        }

        return new RewardContentTable(baseResults, itemResults, mesoStaticResults, mesoResults, expStaticResults);
    }

    private SeasonDataTable ParseSeasonDataTable() {
        return new SeasonDataTable(
            // The arcade, Colosseum and guild championship seasons are the ones the played client finds (CSeasonDataTable::Refresh
            // over its own Table/SeasonData_<type>.xml; its Load reads 7 types: DarkStream, PvP, GuildPvP, UgcmapCommendation,
            // Arcade, WorldChampion, BossColosseum). The client keys its arcade ranking (uiarcademaindialog.cpp), its ranking
            // dialog's season tabs (uigamerankingdialog.cpp GetCategoryTabs) and its guild championship (CGuildInfo::UpdateSeason)
            // by that table, and the data pack's extended table names seasons it has none of.
            Arcade: PlayedSeasons("arcade") ?? ParseSeasonData(parser.ParseSeasonDataArcade()),
            Boss: PlayedSeasons("bosscolosseum") ?? ParseSeasonData(parser.ParseSeasonDataBossColosseum()),
            DarkDescent: ParseSeasonData(parser.ParseSeasonDataDarkStream()),
            GuildPvp: PlayedSeasons("guildpvp") ?? ParseSeasonData(parser.ParseSeasonDataGuildPvp()),
            // Survival and SurvivalSquad are not in the client's season table (no SeasonData_MapleSurvival*.xml is read by
            // CSeasonDataTable::Load): the data pack's rows stay. DarkDescent, UgcMapCommendation and WorldChampionship have
            // a client table but no server reader of them.
            Survival: ParseSeasonData(parser.ParseSeasonDataMapleSurvival()),
            SurvivalSquad: ParseSeasonData(parser.ParseSeasonDataMapleSurvivalSquad()),
            // The rank duel's season is the one the played client finds (CSeasonDataTable::Refresh over its own
            // Table/SeasonData_PvP.xml): the client starts its rating display over when the server names another.
            Pvp: PlayedSeasons("pvp") ?? ParseSeasonData(parser.ParseSeasonDataPvp()),
            UgcMapCommendation: ParseSeasonData(parser.ParseSeasonDataUgcMapCommendation()),
            WorldChampionship: ParseSeasonData(parser.ParseSeasonDataWorldChampion()));

        // The played client's table/<locale>/seasondata_<type>.xml, when it has one; null otherwise.
        IReadOnlyDictionary<int, SeasonDataTable.Entry>? PlayedSeasons(string type) {
            string name = $"table/{FeatureLocaleFilter.Locale.ToLowerInvariant()}/seasondata_{type}.xml";
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = playedReader?.Files.FirstOrDefault(file => file.Name == name);
            if (playedReader == null || entry == null) {
                return null;
            }
            var results = new Dictionary<int, SeasonDataTable.Entry>();
            foreach (XmlNode node in playedReader.GetXmlDocument(entry).SelectNodes("ms2/Season")!) {
                if (node is not XmlElement row || !int.TryParse(row.GetAttribute("seasonID"), out int id)) continue;
                // As the client reads it (CSeasonDataTable::ReadData): every row, a season listed twice keeps its last row.
                if (results.ContainsKey(id)) {
                    Console.WriteLine($"seasondata {type}: season {id} is listed twice in {name}, the last row is kept");
                }
                results[id] = new SeasonDataTable.Entry(
                    Id: id,
                    StartTime: SeasonTime(row.GetAttribute("eventStart"), DateTime.MinValue),
                    EndTime: SeasonTime(row.GetAttribute("eventEnd"), DateTime.MaxValue),
                    Grades: Enumerable.Range(1, 7).Select(grade => int.TryParse(row.GetAttribute($"grade{grade}"), out int value) ? value : 0).ToArray());
            }
            Console.WriteLine($"seasondata {type}: {results.Count} seasons from the played client ({name})");
            return results;
        }

        static DateTime SeasonTime(string value, DateTime fallback) {
            return DateTime.TryParseExact(value, "yyyy-MM-dd-HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time) ? time : fallback;
        }

        IReadOnlyDictionary<int, SeasonDataTable.Entry> ParseSeasonData(IEnumerable<(int, SeasonData)> seasonDataParser) {
            var results = new Dictionary<int, SeasonDataTable.Entry>();

            foreach ((int id, SeasonData seasonData) in seasonDataParser) {
                results.Add(id, new SeasonDataTable.Entry(
                    Id: seasonData.seasonID,
                    StartTime: DateTime.TryParseExact(seasonData.eventStart, "yyyy-MM-dd-HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime startTime) ? startTime : DateTime.MinValue,
                    EndTime: DateTime.TryParseExact(seasonData.eventEnd, "yyyy-MM-dd-HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime endTime) ? endTime : DateTime.MaxValue,
                    Grades: [
                        seasonData.grade1,
                        seasonData.grade2,
                        seasonData.grade3,
                        seasonData.grade4,
                        seasonData.grade5,
                        seasonData.grade6,
                        seasonData.grade7,
                    ]));
            }
            return results;
        }
    }

    // The rank duel grades as the client keeps them (CRankingArenaDataTable::Load): grade 1 to 7; a row with grade 0
    // or 8 and up is skipped.
    private RankDuelGradeTable ParseRankDuelGradeTable() {
        var results = new Dictionary<int, RankDuelGradeTable.Grade>();
        foreach ((int id, PvpRankingDuelMode row) in parser.ParsePvpRankingDuelMode()) {
            if (id is <= 0 or >= 8) {
                continue;
            }
            results[id] = new RankDuelGradeTable.Grade(id, row.gradeRating, row.winnerReward, row.loserReward, row.weeklyRewardMax,
                row.winnerRating, row.loserRating);
        }
        return new RankDuelGradeTable(results);
    }

    // table/individualarena.xml as the client reads it (CIndividualArenaDataTable::Load): one row per arenaType, an
    // empty attribute as 0. The played client's file wins when it has one.
    private IndividualArenaTable ParseIndividualArenaTable() {
        var results = new Dictionary<int, IndividualArenaTable.Entry>();
        foreach (M2dReader? reader in new[] { playedReader, xmlReader }) {
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = reader?.Files.FirstOrDefault(file => file.Name == "table/individualarena.xml");
            if (reader == null || entry == null) {
                continue;
            }
            foreach (XmlNode node in reader.GetXmlDocument(entry).SelectNodes("ms2/individualArena")!) {
                if (node is not XmlElement row || !int.TryParse(row.GetAttribute("arenaType"), out int arenaType)) continue;
                int Read(string name) => int.TryParse(row.GetAttribute(name), out int value) ? value : 0;
                results[arenaType] = new IndividualArenaTable.Entry(arenaType, Read("fieldID"), Read("playerCount"),
                    Read("rewardItemId1"), Read("reward1Winner"), Read("reward1Loser"), Read("rewardItemId2"), Read("reward2Winner"), Read("reward2Loser"));
            }
            break;
        }
        return new IndividualArenaTable(results);
    }

    private SmartPushTable ParseSmartPushTable() {
        var results = new Dictionary<int, SmartPushMetadata>();
        var unknownTypes = new List<string>();
        foreach ((int id, SmartPush smartPush) in parser.ParseSmartPush()) {
            if (!Enum.TryParse(smartPush.actionType, out SmartPushType type)) {
                unknownTypes.Add($"{id}: {smartPush.actionType}");
                type = SmartPushType.none;
            }
            (int requiredItemId, string requiredTagName, int requiredAmount) = SmartPushRules.ParseRequiredItem(smartPush.requireItem);
            ItemTag requiredItemTag = Enum.TryParse(requiredTagName, out ItemTag tag) ? tag : ItemTag.None;
            var requiredItem = new IngredientInfo(requiredItemTag, requiredAmount);

            results.Add(id, new SmartPushMetadata(
                Id: id,
                Content: smartPush.content,
                Type: type,
                Value: smartPush.actionValue,
                MeretCost: smartPush.requireMerat,
                RequiredItem: requiredItem,
                RequiredItemId: requiredItemId));
        }
        DroppedRows.Log("smartpush.xml", "pushes of an unknown actionType, they do nothing", unknownTypes);
        return new SmartPushTable(results);
    }

    // table/maidproperty.xml: a maid's npc and recipe group by maid id (CMaidInfoTable, commonfiles/maid.cpp). The
    // parser has no reader for it, so the rows are read from the played client's pack, else the data folder's.
    private MaidTable ParseMaidTable() {
        var results = new Dictionary<int, MaidTable.Entry>();
        foreach (XmlElement row in ClientRows("maidproperty.xml", "ms2/Property")) {
            MaidTable.Entry? parsed = MaidTable.Row(row.GetAttribute("MaidID"), row.GetAttribute("RecipeGroupID"), row.GetAttribute("NPCID"));
            if (parsed != null) {
                results[parsed.MaidId] = parsed;
            }
        }

        // maidsalary.xml <key id SalaryType SalaryAmount/>: the maid's salary by maid id (CPriceTable::GetSalary). The
        // packs have it only in the folders of their regions (table/kr/, table/na/).
        foreach (XmlElement row in ClientRows("maidsalary.xml", "ms2/key")) {
            if (!int.TryParse(row.GetAttribute("id"), out int maidId) || !results.TryGetValue(maidId, out MaidTable.Entry? maid)) continue;
            int.TryParse(row.GetAttribute("SalaryType"), out int salaryType);
            int.TryParse(row.GetAttribute("SalaryAmount"), out int salary);
            results[maidId] = maid with { SalaryType = salaryType, Salary = Math.Max(0, salary) };
        }

        // table/maidexp.xml <Exp Level Exp/>: the affinity exp of each level (CMaidExpTable).
        var exps = new Dictionary<int, int>();
        foreach (XmlElement row in ClientRows("maidexp.xml", "ms2/Exp")) {
            if (int.TryParse(row.GetAttribute("Level"), out int level) && level > 0 && int.TryParse(row.GetAttribute("Exp"), out int exp)) {
                exps[level] = exp;
            }
        }

        // table/maidrecipe.xml <recipe/>: the recipes a maid crafts (CMaidRecipeTable::Load).
        var recipes = new Dictionary<int, MaidTable.Recipe>();
        foreach (XmlElement row in ClientRows("maidrecipe.xml", "ms2/recipe")) {
            if (!MaidRowAvailable(row)) continue;
            MaidTable.Recipe? recipe = MaidTable.RecipeRow(row.GetAttribute);
            if (recipe == null) {
                Console.WriteLine($"Maid recipe {row.GetAttribute("Id")} dropped: no id, or an ingredient tag the server does not know");
                continue;
            }
            recipes[recipe.Id] = recipe;
        }

        // table/maidrecipegroup.xml <group GroupID RecipeIDs RequireLevels/>: a maid's recipes by group id
        // (CMaidRecipeGroupTable::Load). A row whose two lists differ in length fails the client's whole table, so no
        // group is kept then.
        var groups = new Dictionary<int, IReadOnlyList<MaidTable.RecipeLevel>>();
        foreach (XmlElement row in ClientRows("maidrecipegroup.xml", "ms2/group")) {
            if (!MaidRowAvailable(row)) continue;
            int.TryParse(row.GetAttribute("GroupID"), out int groupId);
            IReadOnlyList<MaidTable.RecipeLevel>? group = MaidTable.GroupRow(row.GetAttribute("RecipeIDs"), row.GetAttribute("RequireLevels"));
            if (group == null) {
                Console.WriteLine($"Maid recipe group {groupId}: RecipeIDs and RequireLevels differ in count, no maid recipe group kept");
                groups.Clear();
                break;
            }
            groups[groupId] = group;
        }

        // The server pack's table/Server/MaidRecipeSvr.xml <recipe/>: the jackpot of each recipe the client lists (the
        // client has no jackpot table; its reward page only shows the flag the server sends). Its other columns
        // (socket data ids, JackpotMood, ImmediatelyCompleteFee) are not used.
        var jackpotRates = new Dictionary<int, float>();
        if (serverReader != null) {
            int jackpots = 0;
            foreach (XmlElement row in MaidRows(serverReader, "table/Server/MaidRecipeSvr.xml", "ms2/recipe")) {
                if (!MaidRowAvailable(row) || !int.TryParse(row.GetAttribute("Id"), out int id) || !recipes.TryGetValue(id, out MaidTable.Recipe? recipe)) continue;
                MaidTable.Jackpot? jackpot = MaidTable.JackpotRow(row.GetAttribute);
                if (jackpot == null) continue;
                recipes[id] = recipe with { Jackpot = jackpot };
                jackpots++;
            }

            // table/Server/MaidGradeInfo.xml <Grade Grade JackpotRate/>: the jackpot factor of a maid grade. The
            // Feel*Rate columns are not used.
            foreach (XmlElement row in MaidRows(serverReader, "table/Server/MaidGradeInfo.xml", "ms2/Grade")) {
                if (MaidTable.GradeRow(row.GetAttribute("Grade"), row.GetAttribute("JackpotRate")) is var (grade, rate)) {
                    jackpotRates[grade] = rate;
                }
            }
            Console.WriteLine($"Maid jackpots: {jackpots} recipes, {jackpotRates.Count} grade rates");
        }

        return new MaidTable(results, exps, recipes, groups, jackpotRates);
    }

    // The played client's string/<directory>/stringcommon.xml (else the data pack's), with where it was read.
    private (XmlDocument Document, string Source)? StringCommon(string directory) => StringCommons(directory).FirstOrDefault();

    // Every copy of string/<directory>/stringcommon.xml: the played client's, then the data pack's.
    private IEnumerable<(XmlDocument Document, string Source)> StringCommons(string directory) {
        string name = $"string/{directory}/{TableNames.STRING_COMMON}";
        foreach ((M2dReader? reader, string pack) in new[] { (playedReader, "played client"), ((M2dReader?) xmlReader, "data pack") }) {
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = reader?.Files.FirstOrDefault(file => file.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (reader != null && entry != null) {
                yield return (reader.GetXmlDocument(entry), $"{pack} {name}");
            }
        }
    }

    // The string folder taken for a region's client. The client keeps its strings under string/<language>/ and picks
    // the folder from its language option, not its region (CFileSystem with the folder SetLanguage sets,
    // localepath.cpp:578-592: kr unless the option says otherwise), so this is the language the region's client
    // usually runs in: English on NA, the region's own elsewhere. A TH or TW client left on the default option reads
    // kr; the packs have no th or tw folder, so on those regions the names come from the English one.
    public static string StringDirectory(string locale) => locale == "NA" ? "en" : locale.ToLowerInvariant();

    // The inventory tab names, from stringcommon.
    private InventoryTabNameTable ParseInventoryTabNames() {
        XmlDocument? document = StringCommon(language)?.Document;
        InventoryTabNameTable table = document == null ? InventoryTabNameTable.Empty : InventoryTabNames(document);
        Console.WriteLine($"string/{language}/{TableNames.STRING_COMMON}: {table.Names.Count} of {InventoryTab.Count} inventory tab names");
        return table;
    }

    // The client's default guild rank names, from the stringcommon of the region's client (StringDirectory): the
    // names that client shows in its own guild window. Each key is taken from the first file that names it: the
    // played client's, then the data pack's, then the same two of the English folder. Each name's file is logged.
    private GuildRankNameTable ParseGuildRankNames() {
        string directory = StringDirectory(locale);
        var sources = new List<(XmlDocument Document, string Source)>();
        foreach (string folder in directory == "en" ? new[] { "en" } : new[] { directory, "en" }) {
            sources.AddRange(StringCommons(folder));
        }
        GuildRankNameTable table = GuildRankNames(sources.Select(source => source.Document).ToArray(), out int[] from);
        Console.WriteLine($"guild rank names ({locale}): {table.Names.Count(name => name.Length > 0)} of {GuildRankNameTable.Keys.Length}");
        for (int i = 0; i < GuildRankNameTable.Keys.Length; i++) {
            Console.WriteLine($"  {GuildRankNameTable.Keys[i]}: {(from[i] < 0 ? "none" : sources[from[i]].Source)}");
        }
        return table;
    }

    // The languages a region's players use: its own client's strings (StringDirectory) and English; the global client
    // has German and Portuguese too.
    private static string[] PlayerLanguages(string locale) =>
        locale == "NA" ? ["en", "de", "pt"] : new[] { StringDirectory(locale), "en" }.Distinct().ToArray();

    // The items' names in the players' languages, from each language's itemname.xml: the played client's, then the
    // data pack's. The names of the ingest's own language are the items' own (ItemMetadata.Name) and left out.
    private ItemNameTable ParseItemNames() {
        IReadOnlyDictionary<int, string>? Names(M2dReader? reader, string folder) {
            string name = $"string/{folder}/{TableNames.ITEM_NAMES}";
            return reader != null && reader.Files.Any(file => file.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ? new ItemParser(reader, folder).ItemNames()
                : null;
        }

        var lists = new List<IReadOnlyDictionary<int, string>>();
        foreach (string folder in PlayerLanguages(locale)) {
            foreach ((M2dReader? reader, string pack) in new[] { (playedReader, "played client"), ((M2dReader?) xmlReader, "data pack") }) {
                if (Names(reader, folder) is { } list) {
                    lists.Add(list);
                    Console.WriteLine($"item names: {list.Count} from {pack} string/{folder}");
                }
            }
        }
        ItemNameTable table = ItemNameTable.Of(Names(xmlReader, language) ?? new Dictionary<int, string>(), lists);
        Console.WriteLine($"item names: {table.Names.Count} items have a name besides the one in {language}");
        return table;
    }

    // Each default rank key's value (GuildRankNameTable.Keys), "" for a key the strings lack; the empty table when
    // none is there. A key listed twice in a file keeps its last value, as for the tab names.
    public static GuildRankNameTable GuildRankNames(XmlDocument document) => GuildRankNames([document], out _);

    // The same over several files in order: a key takes the first file's non-empty value. |from| is that file's
    // index per key, -1 for a key no file names.
    public static GuildRankNameTable GuildRankNames(IReadOnlyList<XmlDocument> documents, out int[] from) {
        var files = documents.Select(document => {
            var values = new Dictionary<string, string>();
            foreach (XmlElement key in document.GetElementsByTagName("key").OfType<XmlElement>()) {
                values[key.GetAttribute("id")] = key.GetAttribute("value");
            }
            return values;
        }).ToArray();
        string[] names = new string[GuildRankNameTable.Keys.Length];
        from = new int[names.Length];
        for (int i = 0; i < names.Length; i++) {
            from[i] = Array.FindIndex(files, values => values.TryGetValue(GuildRankNameTable.Keys[i], out string? value) && value.Length > 0);
            names[i] = from[i] < 0 ? "" : files[from[i]][GuildRankNameTable.Keys[i]];
        }
        return names.Any(name => name.Length > 0) ? new GuildRankNameTable(names) : GuildRankNameTable.Empty;
    }

    // Each tab's <key id=... value=...> (InventoryTab.StringKey). Chosen here: a key listed twice keeps its last value,
    // and a key's feature attribute is not tested (each tab key is listed once, the client's own tabs follow the features).
    public static InventoryTabNameTable InventoryTabNames(XmlDocument document) {
        var values = new Dictionary<string, string>();
        foreach (XmlElement key in document.GetElementsByTagName("key").OfType<XmlElement>()) {
            values[key.GetAttribute("id")] = key.GetAttribute("value");
        }
        var names = new Dictionary<int, string>();
        for (int tab = 0; tab < InventoryTab.Count; tab++) {
            if (InventoryTab.StringKey(tab) is { } id && values.TryGetValue(id, out string? value) && value.Length > 0) {
                names[tab] = value;
            }
        }
        return new InventoryTabNameTable(names);
    }

    // The played client's table/<LOCALE>/userconditionevent.xml (else its table/userconditionevent.xml), the copy its
    // notice dialog reads; without one, the data pack's own when the pack is LOCALE's region.
    private UserConditionEventTable ParseUserConditionEventTable() {
        XmlDocument? document = ClientListedRows.PlayedTable(playedReader, FeatureLocaleFilter.Locale, TableNames.USER_CONDITION_EVENT);
        if (document == null && string.Equals(FeatureLocaleFilter.Locale, PackTables.Locale, StringComparison.OrdinalIgnoreCase)) {
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = xmlReader.Files.FirstOrDefault(file =>
                    file.Name.Equals($"table/{PackTables.Locale.ToLowerInvariant()}/{TableNames.USER_CONDITION_EVENT}", StringComparison.OrdinalIgnoreCase))
                ?? xmlReader.Files.FirstOrDefault(file => file.Name.Equals($"table/{TableNames.USER_CONDITION_EVENT}", StringComparison.OrdinalIgnoreCase));
            document = entry == null ? null : xmlReader.GetXmlDocument(entry);
        }
        UserConditionEventTable table = document == null ? UserConditionEventTable.Empty : UserConditionEvents(document);
        Console.WriteLine($"{TableNames.USER_CONDITION_EVENT}: {table.Entries.Count} rows");
        return table;
    }

    // As CUserConditionEventData::Load reads the rows (commonfiles/userconditioneventdata.cpp): <event id gameEventID>
    // with its <condition> (a row whose condition type is unknown is skipped, as the client skips a condition that
    // does not load), <notify useNotify preview descKey descArg> and <mail useMail context meso merat>, each with its
    // <attachment job itemID itemRank itemCount/> (itemRank 1 when missing or not a number: the client's reader
    // leaves the default when the attribute does not read). Id 0 is skipped (GetEvent(0) finds
    // nothing); an id listed again replaces the row.
    public static UserConditionEventTable UserConditionEvents(XmlDocument document) {
        var rows = new Dictionary<int, UserConditionEventMetadata>();
        foreach (XmlElement row in document.SelectNodes("ms2/event")?.OfType<XmlElement>() ?? []) {
            int id = Int(row, "id");
            if (id == 0 || row.SelectSingleNode("condition") is not XmlElement condition
                || !Enum.TryParse(condition.GetAttribute("type"), out Maple2.Model.Enum.ConditionType type) || !Enum.IsDefined(type)
                || int.TryParse(condition.GetAttribute("type"), out _)) {
                continue;
            }

            UserConditionEventMetadata.NotifyData? notify = null;
            if (row.SelectSingleNode("notify") is XmlElement notifyNode && Int(notifyNode, "useNotify") != 0) {
                notify = new UserConditionEventMetadata.NotifyData(
                    Preview: Int(notifyNode, "preview"),
                    DescKey: notifyNode.GetAttribute("descKey"),
                    DescArg: notifyNode.GetAttribute("descArg"),
                    Attachments: Attachments(notifyNode));
            }
            UserConditionEventMetadata.MailData? mail = null;
            if (row.SelectSingleNode("mail") is XmlElement mailNode && Int(mailNode, "useMail") != 0) {
                mail = new UserConditionEventMetadata.MailData(
                    Context: Int(mailNode, "context"),
                    Meso: Long(mailNode, "meso"),
                    Merat: Long(mailNode, "merat"),
                    Attachments: Attachments(mailNode));
            }
            rows[id] = new UserConditionEventMetadata(id, Int(row, "gameEventID"), type, Long(condition, "code"), Long(condition, "target"), notify, mail);
        }
        return new UserConditionEventTable(rows);

        static UserConditionEventMetadata.Attachment[] Attachments(XmlElement node) =>
            (node.SelectNodes("attachment")?.OfType<XmlElement>() ?? [])
            .Select(attachment => new UserConditionEventMetadata.Attachment(
                Job: Int(attachment, "job"),
                ItemId: Int(attachment, "itemID"),
                Rarity: int.TryParse(attachment.GetAttribute("itemRank"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int rank) ? rank : 1,
                Amount: Int(attachment, "itemCount")))
            .ToArray();

        static int Int(XmlElement node, string name) {
            return int.TryParse(node.GetAttribute(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;
        }

        static long Long(XmlElement node, string name) {
            return long.TryParse(node.GetAttribute(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : 0;
        }
    }

    // The played client's table/<name> (else the data pack's), or null when neither has it.
    private XmlDocument? QuestMaskDocument(string name) {
        XmlDocument? document = ClientListedRows.PlayedTable(playedReader, FeatureLocaleFilter.Locale, name);
        if (document == null) {
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = xmlReader.Files.FirstOrDefault(file =>
                file.Name.Equals($"table/{name}", StringComparison.OrdinalIgnoreCase));
            document = entry == null ? null : xmlReader.GetXmlDocument(entry);
        }
        return document;
    }

    // The trap and npc cubes of the object data. With a played client its row of a cube wins, as for the function cubes
    // (FunctionCubeMapper.PlayedCubesWin).
    private CubeTrapTable ParseCubeTrapTable() {
        var entries = new SortedDictionary<int, CubeTrapTable.Entry>();
        foreach (M2dReader? reader in new[] { xmlReader, playedReader }) {
            if (reader == null) {
                continue;
            }
            foreach ((int id, FunctionCubeRoot root) in new FunctionCubeParser(reader).Parse()) {
                if (CubeTrap(root.FunctionCube.ControlType, root.FunctionCube.skillobject, root.FunctionCube.spawner) is { } entry) {
                    entries[id] = entry;
                } else {
                    entries.Remove(id);
                }
            }
        }
        Console.WriteLine($"{TableNames.CUBE_TRAP}: {entries.Values.Count(entry => entry.SkillId != 0)} trap cubes, {entries.Values.Count(entry => entry.NpcId != 0)} npc cubes");
        return new CubeTrapTable(entries);
    }

    // Every object parses with both nodes; they count only for the cube's own control type. A SpawnNPC cube has a
    // spawner too (the maids, whose npc comes from the maid table, and the monster boxes, whose npcs no data pack has)
    // and gets none here.
    public static CubeTrapTable.Entry? CubeTrap(string controlType, SkillObject? skill, Spawner? spawner) {
        return controlType switch {
            "Skill" when skill is { skillID: > 0 } => new CubeTrapTable.Entry(skill.skillID, (short) Math.Max(1, (int) skill.skillLevel), 0),
            "InstallNPC" when spawner is { npcCount: > 0, npcID: > 0 } => new CubeTrapTable.Entry(0, 0, spawner.npcID),
            _ => null,
        };
    }

    // The played client's table/questmaskportal.xml (else the data pack's): the table masks CheckPortal tries after a
    // portal's own mask. A data set without the file (the GMS2 and NA packs) gets no rows.
    private QuestMaskPortalTable ParseQuestMaskPortalTable() {
        XmlDocument? document = QuestMaskDocument(TableNames.QUEST_MASK_PORTAL);
        QuestMaskPortalTable table = document == null ? QuestMaskPortalTable.Empty : QuestMaskPortals(document);
        Console.WriteLine($"{TableNames.QUEST_MASK_PORTAL}: {table.Fields.Values.Sum(field => field.Count)} portal masks in {table.Fields.Count} fields");
        return table;
    }

    // table/questmaskportal.xml is read by the loader the npc table uses (CQuestMaskTable::LoadFile, Load @0x1407649d0).
    public static QuestMaskPortalTable QuestMaskPortals(XmlDocument document) => new(QuestMaskRows(document));

    // The played client's table/questmasknpc.xml (else the data pack's): the npc masks the client applies.
    private QuestMaskNpcTable ParseQuestMaskNpcTable() {
        XmlDocument? document = QuestMaskDocument(TableNames.QUEST_MASK_NPC);
        QuestMaskNpcTable table = document == null ? new QuestMaskNpcTable(new Dictionary<int, IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>>()) : QuestMaskNpcs(document);
        Console.WriteLine($"{TableNames.QUEST_MASK_NPC}: {table.Fields.Values.Sum(field => field.Count)} npc masks in {table.Fields.Count} fields");
        return table;
    }

    // The parser has no questmasknpc.xml; its rows are read here as CQuestMaskTable::LoadFile reads them
    // (questmasktable.cpp:317): fieldID and key id 0 are skipped, a field listed again adds to the same field, a key
    // listed again replaces its mask, a <mask> of a disabled feature or locale is left out (IsElementAvailable), and a
    // mask is kept only with at least one range and a start quest on each (QuestMask::IsSatisfied).
    public static QuestMaskNpcTable QuestMaskNpcs(XmlDocument document) => new(QuestMaskRows(document));

    private static IReadOnlyDictionary<int, IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>> QuestMaskRows(XmlDocument document) {
        var fields = new Dictionary<int, Dictionary<int, QuestMaskNpcTable.Mask>>();
        foreach (XmlElement field in document.SelectNodes("ms2/field")?.OfType<XmlElement>() ?? []) {
            int fieldId = Int(field, "fieldID");
            if (fieldId == 0) {
                continue;
            }
            if (!fields.TryGetValue(fieldId, out Dictionary<int, QuestMaskNpcTable.Mask>? keys)) {
                fields[fieldId] = keys = [];
            }
            foreach (XmlElement key in field.SelectNodes("key")?.OfType<XmlElement>() ?? []) {
                int npcId = Int(key, "id");
                if (npcId == 0) {
                    continue;
                }
                bool enable = !key.HasAttribute("enableInMask") || Int(key, "enableInMask") != 0;
                var ranges = new List<QuestMaskNpcTable.Range>();
                foreach (XmlElement mask in key.SelectNodes("mask")?.OfType<XmlElement>() ?? []) {
                    if (!ClientListedRows.Available(mask)) {
                        continue;
                    }
                    ranges.Add(new QuestMaskNpcTable.Range(Int(mask, "startQuestID"), Int(mask, "startQuestState"),
                        Int(mask, "endQuestID"), Int(mask, "endQuestState")));
                }
                var result = new QuestMaskNpcTable.Mask(enable, ranges);
                if (QuestMaskRules.Valid(result)) {
                    keys[npcId] = result;
                }
            }
        }
        return fields.ToDictionary(entry => entry.Key, entry => (IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>) entry.Value);

        static int Int(XmlElement node, string name) {
            return int.TryParse(node.GetAttribute(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;
        }
    }

    // The played client's fieldmetadata.xml when there is one (the copy its taxi box and quest window read), else the data pack's
    // table/<pack region>/fieldmetadata.xml. As CFieldMetaTable::Load reads it, a <portal> without targetField repeats
    // the one before it in the same <fieldPortal>.
    private FieldMetaTable ParseFieldMetaTable() {
        XmlDocument? document = ClientListedRows.PlayedTable(playedReader, FeatureLocaleFilter.Locale, TableNames.FIELD_METADATA);
        if (document == null) {
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = xmlReader.Files.FirstOrDefault(file => file.Name == $"table/{PackTables.Locale.ToLowerInvariant()}/{TableNames.FIELD_METADATA}")
                                                                ?? xmlReader.Files.FirstOrDefault(file => file.Name == $"table/{TableNames.FIELD_METADATA}");
            document = entry == null ? null : xmlReader.GetXmlDocument(entry);
        }

        var results = new Dictionary<int, IReadOnlyList<int>>();
        var outdoor = new Dictionary<int, bool>();
        var indoorPortals = new Dictionary<int, IReadOnlyList<int>>();
        var portalFields = new List<int>();
        foreach (XmlNode node in document?.SelectNodes("ms2/fieldPortal")?.Cast<XmlNode>() ?? []) {
            if (node is not XmlElement fieldPortal || !int.TryParse(fieldPortal.GetAttribute("field"), out int field)) continue;
            var targets = new List<int>();
            var indoorTargets = new List<int>();
            int target = 0;
            foreach (XmlNode child in fieldPortal.SelectNodes("portal")!) {
                if (child is not XmlElement portal) continue;
                if (portal.HasAttribute("targetField")) {
                    int.TryParse(portal.GetAttribute("targetField"), out target);
                }
                if (target != 0) {
                    targets.Add(target);
                }
                int.TryParse(portal.GetAttribute("portalIndoor"), out int portalIndoor);
                if (portalIndoor != 0 && target != 0 && !indoorTargets.Contains(target)) {
                    indoorTargets.Add(target);
                }
            }
            results[field] = targets;
            portalFields.Add(field);
            int.TryParse(fieldPortal.GetAttribute("indoor"), out int indoor);
            outdoor[field] = indoor == 0;
            indoorPortals[field] = indoorTargets;
        }
        Dictionary<int, int> indoorParents = FieldMetaTable.BuildIndoorParents(portalFields, outdoor, indoorPortals);

        var npcFields = new Dictionary<int, List<int>>();
        foreach (XmlNode node in document?.SelectNodes("ms2/npc")?.Cast<XmlNode>() ?? []) {
            if (node is not XmlElement npc || !int.TryParse(npc.GetAttribute("id"), out int npcId)) continue;
            foreach (XmlNode child in npc.SelectNodes("field")!) {
                if (child is XmlElement field && int.TryParse(field.GetAttribute("id"), out int fieldId)) {
                    if (!npcFields.TryGetValue(npcId, out List<int>? fields)) {
                        npcFields[npcId] = fields = [];
                    }
                    fields.Add(fieldId);
                }
            }
        }
        // <pet id><field id/></pet>: the fields a pet lives in (fieldmetatable.cpp:330-346), turned into each field's pets.
        var fieldPets = new Dictionary<int, List<int>>();
        foreach (XmlNode node in document?.SelectNodes("ms2/pet")?.Cast<XmlNode>() ?? []) {
            if (node is not XmlElement pet || !int.TryParse(pet.GetAttribute("id"), out int petId)) continue;
            foreach (XmlNode child in pet.SelectNodes("field")!) {
                if (child is XmlElement field && int.TryParse(field.GetAttribute("id"), out int fieldId)) {
                    if (!fieldPets.TryGetValue(fieldId, out List<int>? pets)) {
                        fieldPets[fieldId] = pets = [];
                    }
                    if (!pets.Contains(petId)) {
                        pets.Add(petId);
                    }
                }
            }
        }
        Console.WriteLine($"{TableNames.FIELD_METADATA}: portal targets of {results.Count} fields, fields of {npcFields.Count} npcs, indoor parents of {indoorParents.Count} fields, pets of {fieldPets.Count} fields");
        return new FieldMetaTable(results, npcFields.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<int>) entry.Value), indoorParents,
            fieldPets.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<int>) entry.Value));
    }

    // IsElementAvailable and the locale list, as the client's maid recipe tables check each row.
    private static bool MaidRowAvailable(XmlElement row) {
        return FeatureLocaleFilter.FeatureEnabled(row.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(row.GetAttribute("locale"));
    }

    // The rows of a client table: the played client's copy for LOCALE, else the data pack's for its region
    // (table/<region>/<name> before table/<name> in both).
    private IEnumerable<XmlElement> ClientRows(string name, string path) {
        XmlDocument? document = ClientListedRows.PlayedTable(playedReader, FeatureLocaleFilter.Locale, name)
                                ?? ClientListedRows.PlayedTable(xmlReader, PackTables.Locale, name);
        if (document == null) {
            Console.WriteLine($"{name}: in no pack, no row read");
        }
        return document?.SelectNodes(path)!.OfType<XmlElement>() ?? [];
    }

    private static IEnumerable<XmlElement> MaidRows(M2dReader reader, string file, string path) {
        foreach (Maple2.File.IO.Crypto.Common.PackFileEntry entry in reader.Files.Where(entry => entry.Name.Equals(file, StringComparison.OrdinalIgnoreCase))) {
            foreach (XmlNode node in reader.GetXmlDocument(entry).SelectNodes(path)!) {
                if (node is XmlElement row) yield return row;
            }
        }
    }

    private AutoActionTable ParseAutoActionTable() {
        var results = new Dictionary<string, IReadOnlyDictionary<int, AutoActionMetaData>>();
        IEnumerable<IGrouping<string, AutoActionPricePackage>> groups = tables.Parser("autoactionpricepackage.xml").ParseAutoActionPricePackage()
            .Select(entry => entry.Data)
            .GroupBy(entry => entry.content);
        foreach (IGrouping<string, AutoActionPricePackage> group in groups) {
            var packages = new Dictionary<int, AutoActionMetaData>();
            foreach (AutoActionPricePackage package in group) {
                packages.Add(package.id, new AutoActionMetaData(
                    Content: package.content,
                    Id: package.id,
                    Duration: package.duration,
                    MeretCost: package.merat,
                    MesoCost: package.meso));
            }
            results.Add(group.Key, packages);
        }
        return new AutoActionTable(results);
    }
}
