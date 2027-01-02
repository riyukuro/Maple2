using Maple2.Database.Context;
using Maple2.Model.Common;
using Maple2.Model.Metadata;

namespace Maple2.Database.Storage;

public partial class TableMetadataStorage {
    private readonly Lazy<ChatStickerTable> chatStickerTable;
    private readonly Lazy<DefaultItemsTable> defaultItemsTable;
    private readonly Lazy<ItemBreakTable> itemBreakTable;
    private readonly Lazy<ItemExtractionTable> itemExtractionTable;
    private readonly Lazy<ItemEnchantTransformTable> itemEnchantTransformTable;
    private readonly Lazy<CharacterAbilityTable> characterAbilityTable;
    private readonly Lazy<ClubBuffTable> clubBuffTable;
    private readonly Lazy<UgcCubeCategoryTable> ugcCubeCategoryTable;
    private readonly Lazy<EnchantScrollRecipeTable> enchantScrollRecipeTable;
    private readonly Lazy<FameTable> fameTable;
    private readonly Lazy<DarkStreamTable> darkStreamTable;
    private readonly Lazy<ArcadeGameTable> arcadeGameTable;
    private readonly Lazy<DungeonSeasonTable> dungeonSeasonTable;
    private volatile Lazy<PetEvolutionTable> petEvolutionTable;
    private volatile Lazy<PetExpTable> petExpTable;
    private readonly Lazy<ReactorTable> reactorTable;
    private volatile Lazy<GemstoneUpgradeTable> gemstoneUpgradeTable;
    private readonly Lazy<JobTable> jobTable;
    private readonly Lazy<MagicPathTable> magicPathTable;
    private volatile Lazy<MasteryRecipeTable> masteryRecipeTable;
    private readonly Lazy<MasteryRewardTable> masteryRewardTable;
    private readonly Lazy<MasteryDifferentialFactorTable> masteryDifferentialFactorTable;
    private readonly Lazy<FishingRodTable> fishingRodTable;
    private readonly Lazy<InstrumentTable> instrumentTable;
    private readonly Lazy<InteractObjectTable> interactObjectTable;
    private volatile Lazy<LapenshardUpgradeTable> lapenshardUpgradeTable;
    private readonly Lazy<SetItemTable> setItemTable;
    private readonly Lazy<ItemSocketTable> itemSocketTable;
    private volatile Lazy<GuildTable> guildTable;
    private volatile Lazy<PremiumClubTable> premiumClubTable;
    private readonly Lazy<ColorPaletteTable> colorPaletteTable;
    private readonly Lazy<MeretMarketCategoryTable> meretMarketCategoryTable;
    private readonly Lazy<ShopBeautyCouponTable> shopBeautyCouponTable;
    private readonly Lazy<FurnishingShopTable> furnishingShopTable;
    private readonly Lazy<GachaInfoTable> gachaInfoTable;
    private readonly Lazy<InsigniaTable> insigniaTable;
    private volatile Lazy<ExpTable> expTable;
    private readonly Lazy<CommonExpTable> commonExpTable;
    private readonly Lazy<UgcDesignTable> ugcDesignTable;
    private readonly Lazy<MasteryUgcHousingTable> masteryUgcHousingTable;
    private readonly Lazy<UgcHousingPointRewardTable> ugcHousingPointRewardTable;
    private readonly Lazy<LearningQuestTable> learningQuestTable;
    private readonly Lazy<PrestigeLevelAbilityTable> prestigeLevelAbilityTable;
    private readonly Lazy<PrestigeLevelRewardTable> prestigeLevelRewardTable;
    private readonly Lazy<PrestigeMissionTable> prestigeMissionTable;
    private readonly Lazy<BlackMarketTable> blackMarketTable;
    private readonly Lazy<ChangeJobTable> changeJobTable;
    private readonly Lazy<ChapterBookTable> chapterBookTable;
    private readonly Lazy<FieldMissionTable> fieldMissionTable;
    private readonly Lazy<WorldMapTable> worldMapTable;
    private readonly Lazy<SurvivalSkinInfoTable> survivalSkinInfoTable;
    private readonly Lazy<MapleSurvivalTable> mapleSurvivalTable;
    private readonly Lazy<BannerTable> bannerTable;
    private readonly Lazy<WeddingTable> weddingTable;
    private readonly Lazy<RewardContentTable> rewardContentTable;
    private readonly Lazy<SeasonDataTable> seasonDataTable;
    private readonly Lazy<SmartPushTable> smartPushTable;
    private readonly Lazy<RankDuelGradeTable> rankDuelGradeTable;
    private readonly Lazy<IndividualArenaTable> individualArenaTable;
    private volatile Lazy<AutoActionTable> autoActionTable;
    private readonly Lazy<MaidTable> maidTable;
    private readonly Lazy<FieldMetaTable> fieldMetaTable;
    private readonly Lazy<WeaponActionTable> weaponActionTable;
    private readonly Lazy<QuestMaskNpcTable> questMaskNpcTable;
    private readonly Lazy<QuestMaskPortalTable> questMaskPortalTable;
    private readonly Lazy<CubeTrapTable> cubeTrapTable;
    private readonly Lazy<InventoryTabNameTable> inventoryTabNameTable;
    private readonly Lazy<GuildRankNameTable> guildRankNameTable;
    private readonly Lazy<ItemNameTable> itemNameTable;
    private readonly Lazy<UserConditionEventTable> userConditionEventTable;
    private readonly Lazy<PaybackTable> paybackTable;
    private readonly Lazy<MentoringConfigTable> mentoringConfigTable;
    private readonly Lazy<SkillSetTable> skillSetTable;
    private readonly Lazy<SkillTierTable> skillTierTable;

    private readonly Lazy<EnchantScrollTable> enchantScrollTable;
    private readonly Lazy<ItemRemakeScrollTable> itemRemakeScrollTable;
    private readonly Lazy<ItemRepackingScrollTable> itemRepackingScrollTable;
    private readonly Lazy<ItemSocketScrollTable> itemSocketScrollTable;
    private readonly Lazy<ItemExchangeScrollTable> itemExchangeScrollTable;

    private readonly Lazy<ItemOptionConstantTable> itemOptionConstantTable;
    private readonly Lazy<ItemOptionRandomTable> itemOptionRandomTable;
    private readonly Lazy<ItemOptionStaticTable> itemOptionStaticTable;
    private readonly Lazy<ItemOptionPickTable> itemOptionPickTable;
    private readonly Lazy<ItemVariationTable> itemVariationTable;
    private readonly Lazy<ClientItemOptionTable> clientItemOptionTable;
    private readonly Lazy<ItemEquipVariationTable> accVariationTable;
    private readonly Lazy<ItemEquipVariationTable> armorVariationTable;
    private readonly Lazy<ItemEquipVariationTable> petVariationTable;
    private readonly Lazy<ItemEquipVariationTable> weaponVariationTable;

    private volatile Lazy<DungeonRoomTable> dungeonRoomTable;
    private readonly Lazy<DungeonRankRewardTable> dungeonRankRewardTable;
    private readonly Lazy<DungeonConfigTable> dungeonConfigTable;
    private readonly Lazy<DungeonMissionTable> dungeonMissionTable;
    private readonly Lazy<DungeonRoundDataTable> dungeonRoundDataTable;

    public ChatStickerTable ChatStickerTable => chatStickerTable.Value;
    public DefaultItemsTable DefaultItemsTable => defaultItemsTable.Value;
    public ItemBreakTable ItemBreakTable => itemBreakTable.Value;
    public ItemExtractionTable ItemExtractionTable => itemExtractionTable.Value;
    public ItemEnchantTransformTable ItemEnchantTransformTable => itemEnchantTransformTable.Value;
    public CharacterAbilityTable CharacterAbilityTable => characterAbilityTable.Value;
    public ClubBuffTable ClubBuffTable => clubBuffTable.Value;
    public UgcCubeCategoryTable UgcCubeCategoryTable => ugcCubeCategoryTable.Value;
    public EnchantScrollRecipeTable EnchantScrollRecipeTable => enchantScrollRecipeTable.Value;
    public FameTable FameTable => fameTable.Value;
    public DarkStreamTable DarkStreamTable => darkStreamTable.Value;
    public ArcadeGameTable ArcadeGameTable => arcadeGameTable.Value;
    public DungeonSeasonTable DungeonSeasonTable => dungeonSeasonTable.Value;
    public PetEvolutionTable PetEvolutionTable => petEvolutionTable.Value;
    public PetExpTable PetExpTable => petExpTable.Value;
    public ReactorTable ReactorTable => reactorTable.Value;
    public GemstoneUpgradeTable GemstoneUpgradeTable => gemstoneUpgradeTable.Value;
    public JobTable JobTable => jobTable.Value;
    public MagicPathTable MagicPathTable => magicPathTable.Value;
    public MasteryRecipeTable MasteryRecipeTable => masteryRecipeTable.Value;
    public MasteryRewardTable MasteryRewardTable => masteryRewardTable.Value;
    public MasteryDifferentialFactorTable MasteryDifferentialFactorTable => masteryDifferentialFactorTable.Value;
    public FishingRodTable FishingRodTable => fishingRodTable.Value;
    public InstrumentTable InstrumentTable => instrumentTable.Value;
    public InteractObjectTable InteractObjectTable => interactObjectTable.Value;
    public LapenshardUpgradeTable LapenshardUpgradeTable => lapenshardUpgradeTable.Value;
    public SetItemTable SetItemTable => setItemTable.Value;
    public ItemSocketTable ItemSocketTable => itemSocketTable.Value;
    public GuildTable GuildTable => guildTable.Value;
    public PremiumClubTable PremiumClubTable => premiumClubTable.Value;
    public ColorPaletteTable ColorPaletteTable => colorPaletteTable.Value;
    public MeretMarketCategoryTable MeretMarketCategoryTable => meretMarketCategoryTable.Value;
    public ShopBeautyCouponTable ShopBeautyCouponTable => shopBeautyCouponTable.Value;
    public FurnishingShopTable FurnishingShopTable => furnishingShopTable.Value;
    public GachaInfoTable GachaInfoTable => gachaInfoTable.Value;
    public InsigniaTable InsigniaTable => insigniaTable.Value;
    public ExpTable ExpTable => expTable.Value;
    public CommonExpTable CommonExpTable => commonExpTable.Value;
    public UgcDesignTable UgcDesignTable => ugcDesignTable.Value;
    public MasteryUgcHousingTable MasteryUgcHousingTable => masteryUgcHousingTable.Value;
    public UgcHousingPointRewardTable UgcHousingPointRewardTable => ugcHousingPointRewardTable.Value;
    public LearningQuestTable LearningQuestTable => learningQuestTable.Value;
    public PrestigeLevelAbilityTable PrestigeLevelAbilityTable => prestigeLevelAbilityTable.Value;
    public PrestigeLevelRewardTable PrestigeLevelRewardTable => prestigeLevelRewardTable.Value;
    public PrestigeMissionTable PrestigeMissionTable => prestigeMissionTable.Value;
    public BlackMarketTable BlackMarketTable => blackMarketTable.Value;
    public ChangeJobTable ChangeJobTable => changeJobTable.Value;
    public ChapterBookTable ChapterBookTable => chapterBookTable.Value;
    public FieldMissionTable FieldMissionTable => fieldMissionTable.Value;
    public WorldMapTable WorldMapTable => worldMapTable.Value;
    public SurvivalSkinInfoTable SurvivalSkinInfoTable => survivalSkinInfoTable.Value;
    public MapleSurvivalTable MapleSurvivalTable => mapleSurvivalTable.Value;
    public BannerTable BannerTable => bannerTable.Value;
    public WeddingTable WeddingTable => weddingTable.Value;
    public RewardContentTable RewardContentTable => rewardContentTable.Value;
    public SeasonDataTable SeasonDataTable => seasonDataTable.Value;
    public SmartPushTable SmartPushTable => smartPushTable.Value;
    public RankDuelGradeTable RankDuelGradeTable => rankDuelGradeTable.Value;
    public IndividualArenaTable IndividualArenaTable => individualArenaTable.Value;
    public AutoActionTable AutoActionTable => autoActionTable.Value;
    public MaidTable MaidTable => maidTable.Value;
    public FieldMetaTable FieldMetaTable => fieldMetaTable.Value;
    public WeaponActionTable WeaponActionTable => weaponActionTable.Value;
    public QuestMaskNpcTable QuestMaskNpcTable => questMaskNpcTable.Value;
    public QuestMaskPortalTable QuestMaskPortalTable => questMaskPortalTable.Value;
    public CubeTrapTable CubeTrapTable => cubeTrapTable.Value;
    public InventoryTabNameTable InventoryTabNameTable => inventoryTabNameTable.Value;
    public GuildRankNameTable GuildRankNameTable => guildRankNameTable.Value;
    public ItemNameTable ItemNameTable => itemNameTable.Value;
    public UserConditionEventTable UserConditionEventTable => userConditionEventTable.Value;
    public PaybackTable PaybackTable => paybackTable.Value;
    public MentoringConfigTable MentoringConfigTable => mentoringConfigTable.Value;
    public SkillSetTable SkillSetTable => skillSetTable.Value;
    // Empty in a database ingested before the table: no item raises a skill then, as before.
    public SkillTierTable SkillTierTable => skillTierTable.Value;

    public EnchantScrollTable EnchantScrollTable => enchantScrollTable.Value;
    public ItemRemakeScrollTable ItemRemakeScrollTable => itemRemakeScrollTable.Value;
    public ItemRepackingScrollTable ItemRepackingScrollTable => itemRepackingScrollTable.Value;
    public ItemSocketScrollTable ItemSocketScrollTable => itemSocketScrollTable.Value;
    public ItemExchangeScrollTable ItemExchangeScrollTable => itemExchangeScrollTable.Value;

    public ItemOptionConstantTable ItemOptionConstantTable => itemOptionConstantTable.Value;
    public ItemOptionRandomTable ItemOptionRandomTable => itemOptionRandomTable.Value;
    public ItemOptionStaticTable ItemOptionStaticTable => itemOptionStaticTable.Value;
    public ItemOptionPickTable ItemOptionPickTable => itemOptionPickTable.Value;
    public ItemVariationTable ItemVariationTable => itemVariationTable.Value;
    public ClientItemOptionTable ClientItemOptionTable => clientItemOptionTable.Value;
    public ItemEquipVariationTable AccessoryVariationTable => accVariationTable.Value;
    public ItemEquipVariationTable ArmorVariationTable => armorVariationTable.Value;
    public ItemEquipVariationTable PetVariationTable => petVariationTable.Value;
    public ItemEquipVariationTable WeaponVariationTable => weaponVariationTable.Value;

    public DungeonRoomTable DungeonRoomTable => dungeonRoomTable.Value;
    public DungeonRankRewardTable DungeonRankRewardTable => dungeonRankRewardTable.Value;
    public DungeonConfigTable DungeonConfigTable => dungeonConfigTable.Value;
    public DungeonMissionTable DungeonMissionTable => dungeonMissionTable.Value;
    public DungeonRoundDataTable DungeonRoundDataTable => dungeonRoundDataTable.Value;

    public TableMetadataStorage(MetadataContext context) {
        this.context = context;
        chatStickerTable = Retrieve<ChatStickerTable>(context, TableNames.CHAT_EMOTICON);
        defaultItemsTable = Retrieve<DefaultItemsTable>(context, TableNames.DEFAULT_ITEMS);
        itemBreakTable = Retrieve<ItemBreakTable>(context, TableNames.ITEM_BREAK_INGREDIENT);
        itemExtractionTable = Retrieve<ItemExtractionTable>(context, TableNames.ITEM_EXTRACTION);
        itemEnchantTransformTable = Retrieve<ItemEnchantTransformTable>(context, TableNames.ITEM_ENCHANT_TRANSFORM);
        characterAbilityTable = Retrieve<CharacterAbilityTable>(context, TableNames.CHARACTER_ABILITY);
        clubBuffTable = Retrieve<ClubBuffTable>(context, TableNames.CLUB_BUFF);
        ugcCubeCategoryTable = Retrieve<UgcCubeCategoryTable>(context, TableNames.UGC_CUBE_CATEGORY);
        enchantScrollRecipeTable = Retrieve<EnchantScrollRecipeTable>(context, TableNames.ENCHANT_SCROLL_RECIPE);
        fameTable = Retrieve<FameTable>(context, TableNames.FAME);
        darkStreamTable = Retrieve<DarkStreamTable>(context, TableNames.DARK_STREAM);
        arcadeGameTable = Retrieve<ArcadeGameTable>(context, TableNames.ARCADE_GAME);
        dungeonSeasonTable = Retrieve<DungeonSeasonTable>(context, TableNames.DUNGEON_SEASON);
        petEvolutionTable = Retrieve<PetEvolutionTable>(context, TableNames.PET_EVOLUTION);
        petExpTable = Retrieve<PetExpTable>(context, TableNames.PET_EXP);
        reactorTable = Retrieve<ReactorTable>(context, TableNames.REACTOR);
        gemstoneUpgradeTable = Retrieve<GemstoneUpgradeTable>(context, TableNames.ITEM_GEMSTONE_UPGRADE);
        jobTable = Retrieve<JobTable>(context, TableNames.JOB);
        magicPathTable = Retrieve<MagicPathTable>(context, TableNames.MAGIC_PATH);
        masteryRecipeTable = Retrieve<MasteryRecipeTable>(context, TableNames.MASTERY_RECIPE);
        masteryRewardTable = Retrieve<MasteryRewardTable>(context, TableNames.MASTERY);
        masteryDifferentialFactorTable = Retrieve<MasteryDifferentialFactorTable>(context, TableNames.MASTERYT_DIFFERENTIAL_FACTOR);
        fishingRodTable = Retrieve<FishingRodTable>(context, TableNames.FISHING_ROD);
        instrumentTable = Retrieve<InstrumentTable>(context, TableNames.INSTRUMENT_CATEGORY_INFO);
        interactObjectTable = Retrieve<InteractObjectTable>(context, TableNames.INTERACT_OBJECT);
        lapenshardUpgradeTable = Retrieve<LapenshardUpgradeTable>(context, TableNames.ITEM_LAPENSHARD_UPGRADE);
        setItemTable = Retrieve<SetItemTable>(context, TableNames.SET_ITEM);
        itemSocketTable = Retrieve<ItemSocketTable>(context, TableNames.ITEM_SOCKET);
        guildTable = Retrieve<GuildTable>(context, TableNames.GUILD);
        premiumClubTable = Retrieve<PremiumClubTable>(context, TableNames.VIP);
        colorPaletteTable = Retrieve<ColorPaletteTable>(context, TableNames.COLOR_PALETTE);
        meretMarketCategoryTable = Retrieve<MeretMarketCategoryTable>(context, TableNames.MERET_MARKET_CATEGORY);
        shopBeautyCouponTable = Retrieve<ShopBeautyCouponTable>(context, TableNames.SHOP_BEAUTY_COUPON);
        furnishingShopTable = Retrieve<FurnishingShopTable>(context, TableNames.SHOP_FURNISHING);
        gachaInfoTable = Retrieve<GachaInfoTable>(context, TableNames.GACHA_INFO);
        insigniaTable = Retrieve<InsigniaTable>(context, TableNames.NAME_TAG_SYMBOL);
        expTable = Retrieve<ExpTable>(context, TableNames.EXP);
        commonExpTable = Retrieve<CommonExpTable>(context, TableNames.COMMON_EXP);
        ugcDesignTable = Retrieve<UgcDesignTable>(context, TableNames.UGC_DESIGN);
        masteryUgcHousingTable = Retrieve<MasteryUgcHousingTable>(context, TableNames.MASTERY_UGC_HOUSING);
        ugcHousingPointRewardTable = Retrieve<UgcHousingPointRewardTable>(context, TableNames.UGC_HOUSING_POINT_REWARD);
        learningQuestTable = Retrieve<LearningQuestTable>(context, TableNames.LEARNING_QUEST);
        prestigeLevelAbilityTable = Retrieve<PrestigeLevelAbilityTable>(context, TableNames.PRESTIGE_LEVEL_ABILITY);
        prestigeLevelRewardTable = Retrieve<PrestigeLevelRewardTable>(context, TableNames.PRESTIGE_LEVEL_REWARD);
        prestigeMissionTable = Retrieve<PrestigeMissionTable>(context, TableNames.PRESTIGE_MISSION);
        blackMarketTable = Retrieve<BlackMarketTable>(context, TableNames.BLACK_MARKET_TABLE);
        changeJobTable = Retrieve<ChangeJobTable>(context, TableNames.CHANGE_JOB);
        chapterBookTable = Retrieve<ChapterBookTable>(context, TableNames.CHAPTER_BOOK);
        fieldMissionTable = Retrieve<FieldMissionTable>(context, TableNames.FIELD_MISSION);
        worldMapTable = Retrieve<WorldMapTable>(context, TableNames.WORLD_MAP);
        survivalSkinInfoTable = Retrieve<SurvivalSkinInfoTable>(context, TableNames.SURVIVAL_SKIN_INFO);
        mapleSurvivalTable = Retrieve<MapleSurvivalTable>(context, TableNames.MAPLE_SURVIVAL);
        bannerTable = Retrieve<BannerTable>(context, TableNames.BANNER);
        weddingTable = Retrieve<WeddingTable>(context, TableNames.WEDDING);
        rewardContentTable = Retrieve<RewardContentTable>(context, TableNames.REWARD_CONTENT);
        enchantScrollTable = Retrieve<EnchantScrollTable>(context, TableNames.ENCHANT_SCROLL);
        itemRemakeScrollTable = Retrieve<ItemRemakeScrollTable>(context, TableNames.ITEM_REMAKE_SCROLL);
        itemRepackingScrollTable = Retrieve<ItemRepackingScrollTable>(context, TableNames.ITEM_REPACKING_SCROLL);
        itemSocketScrollTable = Retrieve<ItemSocketScrollTable>(context, TableNames.ITEM_SOCKET_SCROLL);
        itemExchangeScrollTable = Retrieve<ItemExchangeScrollTable>(context, TableNames.ITEM_EXCHANGE_SCROLL);
        itemOptionConstantTable = Retrieve<ItemOptionConstantTable>(context, TableNames.ITEM_OPTION_CONSTANT);
        itemOptionRandomTable = Retrieve<ItemOptionRandomTable>(context, TableNames.ITEM_OPTION_RANDOM);
        itemOptionStaticTable = Retrieve<ItemOptionStaticTable>(context, TableNames.ITEM_OPTION_STATIC);
        itemOptionPickTable = Retrieve<ItemOptionPickTable>(context, TableNames.ITEM_OPTION_PICK);
        itemVariationTable = Retrieve<ItemVariationTable>(context, TableNames.ITEM_OPTION_VARIATION);
        clientItemOptionTable = Retrieve(context, TableNames.CLIENT_ITEM_OPTION, ClientItemOptionTable.Empty);
        accVariationTable = Retrieve<ItemEquipVariationTable>(context, TableNames.ITEM_OPTION_VARIATION_ACC);
        armorVariationTable = Retrieve<ItemEquipVariationTable>(context, TableNames.ITEM_OPTION_VARIATION_ARMOR);
        petVariationTable = Retrieve<ItemEquipVariationTable>(context, TableNames.ITEM_OPTION_VARIATION_PET);
        weaponVariationTable = Retrieve<ItemEquipVariationTable>(context, TableNames.ITEM_OPTION_VARIATION_WEAPON);
        dungeonRoomTable = Retrieve<DungeonRoomTable>(context, TableNames.DUNGEON_ROOM);
        dungeonRankRewardTable = Retrieve<DungeonRankRewardTable>(context, TableNames.DUNGEON_RANK_REWARD);
        dungeonConfigTable = Retrieve<DungeonConfigTable>(context, TableNames.DUNGEON_CONFIG);
        dungeonMissionTable = Retrieve<DungeonMissionTable>(context, TableNames.DUNGEON_MISSION);
        dungeonRoundDataTable = Retrieve<DungeonRoundDataTable>(context, TableNames.DUNGEON_ROUND_DATA);
        seasonDataTable = Retrieve<SeasonDataTable>(context, TableNames.SEASON_DATA);
        smartPushTable = Retrieve<SmartPushTable>(context, TableNames.SMART_PUSH);
        rankDuelGradeTable = Retrieve<RankDuelGradeTable>(context, TableNames.RANK_DUEL_GRADE);
        individualArenaTable = Retrieve<IndividualArenaTable>(context, TableNames.INDIVIDUAL_ARENA);
        autoActionTable = Retrieve<AutoActionTable>(context, TableNames.AUTO_ACTION);
        maidTable = Retrieve<MaidTable>(context, TableNames.MAID_PROPERTY);
        fieldMetaTable = Retrieve<FieldMetaTable>(context, TableNames.FIELD_METADATA);
        weaponActionTable = Retrieve<WeaponActionTable>(context, TableNames.WEAPON_ACTION);
        questMaskNpcTable = Retrieve<QuestMaskNpcTable>(context, TableNames.QUEST_MASK_NPC);
        // A metadata db ingested before this table has no row: no portal has a table mask, so a portal follows its own mask and enable flag.
        questMaskPortalTable = Retrieve(context, TableNames.QUEST_MASK_PORTAL, QuestMaskPortalTable.Empty);
        // A metadata db ingested before this table has no row: its notices name a tab by the server's type name.
        inventoryTabNameTable = Retrieve(context, TableNames.STRING_COMMON, InventoryTabNameTable.Empty);
        // A metadata db ingested before this table has no row: rank names are shown as stored.
        guildRankNameTable = Retrieve(context, TableNames.GUILD_RANK_NAMES, GuildRankNameTable.Empty);
        // A metadata db ingested before this table has no row: searches know the items' ingested names only.
        itemNameTable = Retrieve(context, TableNames.ITEM_NAMES, ItemNameTable.Empty);
        // A metadata db ingested before this table has no row: no user condition rows.
        userConditionEventTable = Retrieve(context, TableNames.USER_CONDITION_EVENT, UserConditionEventTable.Empty);
        // A metadata db ingested before this table has no row: no payback levels.
        paybackTable = Retrieve(context, TableNames.PAYBACK, PaybackTable.Empty);
        // A metadata db ingested before this table has no row: the KMS2 file's values, which the server held before.
        mentoringConfigTable = Retrieve(context, TableNames.MENTORING_CONFIG, MentoringConfigTable.Kms2);
        // A metadata db ingested before this table has no row: no skill set gives a skill.
        skillSetTable = Retrieve(context, TableNames.SKILL_SET, SkillSetTable.Empty);
        skillTierTable = Retrieve(context, TableNames.SKILL_TIER, SkillTierTable.Empty);
        // A metadata db ingested before this table has no row: no home cube has a trap skill or an npc.
        cubeTrapTable = Retrieve(context, TableNames.CUBE_TRAP, CubeTrapTable.Empty);

    }

    private static Lazy<T> Retrieve<T>(MetadataContext context, string key) where T : Table {
        var result = new Lazy<T>(() => {
            TableMetadata? row = context.Read(read => read.TableMetadata.Find(key));
            if (row?.Table is not T result) {
                throw new InvalidOperationException($"Row does not exist: {key}. Rerun Ingest!");
            }

            return result;
        });

#if !DEBUG
        // No lazy loading for RELEASE build.
        _ = result.Value;
#endif
        return result;
    }

    // As Retrieve, but a missing row gives the fallback instead of throwing.
    private static Lazy<T> Retrieve<T>(MetadataContext context, string key, T fallback) where T : Table {
        var result = new Lazy<T>(() => {
            return context.Read(read => read.TableMetadata.Find(key))?.Table as T ?? fallback;
        });

#if !DEBUG
        _ = result.Value;
#endif
        return result;
    }
}
