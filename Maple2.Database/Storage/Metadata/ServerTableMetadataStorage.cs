using Maple2.Database.Context;
using Maple2.Model.Common;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;

namespace Maple2.Database.Storage;

public partial class ServerTableMetadataStorage {
    private readonly Lazy<InstanceFieldTable> instanceFieldTable;
    private readonly Lazy<ScriptConditionTable> scriptConditionTable;
    private readonly Lazy<ScriptFunctionTable> scriptFunctionTable;
    private readonly Lazy<ScriptEventConditionTable> scriptEventConditionTable;
    private readonly Lazy<JobConditionTable> jobConditionTable;
    private readonly Lazy<BonusGameTable> bonusGameTable;
    private readonly Lazy<GlobalDropItemBoxTable> globalDropItemBoxTable;
    private readonly Lazy<UserStatTable> userStatTable;
    private readonly Lazy<IndividualDropItemTable> individualDropItemTable;
    private readonly Lazy<PrestigeExpTable> prestigeExpTable;
    private readonly Lazy<PrestigeIdExpTable> prestigeIdExpTable;
    private readonly Lazy<TimeEventTable> timeEventTable;
    private readonly Lazy<GameEventTable> gameEventTable;
    private readonly Lazy<OxQuizTable> oxQuizTable;
    private readonly Lazy<ItemMergeTable> itemMergeTable;
    private readonly Lazy<ShopTable> shopTable;
    private readonly Lazy<ShopItemTable> shopItemTable;
    private readonly Lazy<BeautyShopTable> beautyShopTable;
    private readonly Lazy<MeretMarketTable> meretMarketTable;
    private readonly Lazy<FishTable> fishTable;
    private readonly Lazy<CombineSpawnTable> combineSpawnTable;
    private readonly Lazy<EnchantOptionTable> enchantOptionTable;
    private readonly Lazy<UnlimitedEnchantOptionTable> unlimitedEnchantOptionTable;
    private volatile Lazy<ConstantsTable> constantsTable;
    private readonly Lazy<RoomRandomTable> roomRandomTable;
    private readonly Lazy<NpcStatFactorTable> npcStatFactorTable;
    private readonly Lazy<MonsterExpTable> monsterExpTable;
    private readonly Lazy<ArcadeRewardTable> arcadeRewardTable;
    private readonly Lazy<HideAndSeekTable> hideAndSeekTable;
    private readonly Lazy<BirthdayTable> birthdayTable;
    private readonly Lazy<TermTagTable> termTagTable;
    private readonly Lazy<FeatureTable> featureTable;
    private readonly Lazy<WorldChampionTable> worldChampionTable;
    private readonly Lazy<PcBangTable> pcBangTable;
    private readonly Lazy<EnchantLimitTable> enchantLimitTable;
    private readonly Lazy<PromotionTable> promotionTable;
    private readonly Lazy<GlobalFactorTable> globalFactorTable;
    private readonly Lazy<DungeonScoreBonusTable> dungeonScoreBonusTable;

    public InstanceFieldTable InstanceFieldTable => instanceFieldTable.Value;
    public ScriptConditionTable ScriptConditionTable => scriptConditionTable.Value;
    public ScriptFunctionTable ScriptFunctionTable => scriptFunctionTable.Value;
    public ScriptEventConditionTable ScriptEventConditionTable => scriptEventConditionTable.Value;
    public JobConditionTable JobConditionTable => jobConditionTable.Value;
    public BonusGameTable BonusGameTable => bonusGameTable.Value;
    public GlobalDropItemBoxTable GlobalDropItemBoxTable => globalDropItemBoxTable.Value;
    public UserStatTable UserStatTable => userStatTable.Value;
    public IndividualDropItemTable IndividualDropItemTable => individualDropItemTable.Value;
    public PrestigeExpTable PrestigeExpTable => prestigeExpTable.Value;
    public PrestigeIdExpTable PrestigeIdExpTable => prestigeIdExpTable.Value;
    public TimeEventTable TimeEventTable => timeEventTable.Value;
    public GameEventTable GameEventTable => gameEventTable.Value;
    public OxQuizTable OxQuizTable => oxQuizTable.Value;
    public ItemMergeTable ItemMergeTable => itemMergeTable.Value;
    public ShopTable ShopTable => shopTable.Value;
    public ShopItemTable ShopItemTable => shopItemTable.Value;
    public BeautyShopTable BeautyShopTable => beautyShopTable.Value;
    public MeretMarketTable MeretMarketTable => meretMarketTable.Value;
    public FishTable FishTable => fishTable.Value;
    public CombineSpawnTable CombineSpawnTable => combineSpawnTable.Value;
    public EnchantOptionTable EnchantOptionTable => enchantOptionTable.Value;
    public UnlimitedEnchantOptionTable UnlimitedEnchantOptionTable => unlimitedEnchantOptionTable.Value;
    public ConstantsTable ConstantsTable => constantsTable.Value;
    public RoomRandomTable RoomRandomTable => roomRandomTable.Value;
    public NpcStatFactorTable NpcStatFactorTable => npcStatFactorTable.Value;
    public MonsterExpTable MonsterExpTable => monsterExpTable.Value;
    public ArcadeRewardTable ArcadeRewardTable => arcadeRewardTable.Value;
    public HideAndSeekTable HideAndSeekTable => hideAndSeekTable.Value;
    public BirthdayTable BirthdayTable => birthdayTable.Value;
    public TermTagTable TermTagTable => termTagTable.Value;
    public FeatureTable FeatureTable => featureTable.Value;
    public WorldChampionTable WorldChampionTable => worldChampionTable.Value;
    public PcBangTable PcBangTable => pcBangTable.Value;
    public EnchantLimitTable EnchantLimitTable => enchantLimitTable.Value;
    public PromotionTable PromotionTable => promotionTable.Value;
    public GlobalFactorTable GlobalFactorTable => globalFactorTable.Value;
    public DungeonScoreBonusTable DungeonScoreBonusTable => dungeonScoreBonusTable.Value;

    public ServerTableMetadataStorage(MetadataContext context) {
        this.context = context;
        instanceFieldTable = Retrieve<InstanceFieldTable>(context, ServerTableNames.INSTANCE_FIELD);
        scriptConditionTable = Retrieve<ScriptConditionTable>(context, ServerTableNames.SCRIPT_CONDITION);
        scriptFunctionTable = Retrieve<ScriptFunctionTable>(context, ServerTableNames.SCRIPT_FUNCTION);
        scriptEventConditionTable = Retrieve<ScriptEventConditionTable>(context, ServerTableNames.SCRIPT_EVENT);
        jobConditionTable = Retrieve<JobConditionTable>(context, ServerTableNames.JOB_CONDITION);
        bonusGameTable = Retrieve<BonusGameTable>(context, ServerTableNames.BONUS_GAME);
        globalDropItemBoxTable = Retrieve<GlobalDropItemBoxTable>(context, ServerTableNames.GLOBAL_DROP_ITEM_BOX);
        userStatTable = Retrieve<UserStatTable>(context, ServerTableNames.USER_STAT);
        individualDropItemTable = Retrieve<IndividualDropItemTable>(context, ServerTableNames.INDIVIDUAL_DROP_ITEM);
        prestigeExpTable = Retrieve<PrestigeExpTable>(context, ServerTableNames.PRESTIGE_EXP);
        prestigeIdExpTable = Retrieve<PrestigeIdExpTable>(context, ServerTableNames.PRESTIGE_ID_EXP);
        timeEventTable = Retrieve<TimeEventTable>(context, ServerTableNames.TIME_EVENT);
        gameEventTable = Retrieve<GameEventTable>(context, ServerTableNames.GAME_EVENT);
        oxQuizTable = Retrieve<OxQuizTable>(context, ServerTableNames.OX_QUIZ);
        itemMergeTable = Retrieve<ItemMergeTable>(context, ServerTableNames.ITEM_MERGE);
        shopTable = Retrieve<ShopTable>(context, ServerTableNames.SHOP);
        shopItemTable = Retrieve<ShopItemTable>(context, ServerTableNames.SHOP_ITEM);
        beautyShopTable = Retrieve<BeautyShopTable>(context, ServerTableNames.BEAUTY_SHOP);
        meretMarketTable = Retrieve<MeretMarketTable>(context, ServerTableNames.MERET_MARKET);
        fishTable = Retrieve<FishTable>(context, ServerTableNames.FISH);
        combineSpawnTable = Retrieve<CombineSpawnTable>(context, ServerTableNames.COMBINE_SPAWN);
        enchantOptionTable = Retrieve<EnchantOptionTable>(context, ServerTableNames.ENCHANT_OPTION);
        unlimitedEnchantOptionTable = Retrieve<UnlimitedEnchantOptionTable>(context, ServerTableNames.UNLIMITED_ENCHANT_OPTION);
        constantsTable = Retrieve<ConstantsTable>(context, ServerTableNames.CONSTANTS);
        roomRandomTable = Retrieve<RoomRandomTable>(context, ServerTableNames.ROOM_RANDOM);
        npcStatFactorTable = Retrieve<NpcStatFactorTable>(context, ServerTableNames.NPC_STAT_FACTOR);
        monsterExpTable = Retrieve<MonsterExpTable>(context, ServerTableNames.MONSTER_EXP);
        arcadeRewardTable = Retrieve<ArcadeRewardTable>(context, ServerTableNames.ARCADE_REWARD);
        hideAndSeekTable = Retrieve<HideAndSeekTable>(context, ServerTableNames.HIDE_AND_SEEK);
        birthdayTable = Retrieve<BirthdayTable>(context, ServerTableNames.BIRTHDAY);
        termTagTable = Retrieve<TermTagTable>(context, ServerTableNames.TERM_TAG);
        featureTable = Retrieve<FeatureTable>(context, ServerTableNames.FEATURE);
        worldChampionTable = Retrieve<WorldChampionTable>(context, ServerTableNames.WORLD_CHAMPION);
        pcBangTable = Retrieve<PcBangTable>(context, ServerTableNames.PC_BANG);
        enchantLimitTable = Retrieve<EnchantLimitTable>(context, ServerTableNames.ENCHANT_LIMIT);
        promotionTable = Retrieve<PromotionTable>(context, ServerTableNames.PROMOTION);
        globalFactorTable = Retrieve<GlobalFactorTable>(context, ServerTableNames.GLOBAL_FACTOR);
        dungeonScoreBonusTable = Retrieve(context, ServerTableNames.DUNGEON_SCORE_BONUS, DungeonScoreBonusTable.Empty);
    }

    public IEnumerable<GameEvent> GetGameEvents() {
        foreach ((int id, GameEventMetadata gameEvent) in GameEventTable.Entries) {
            if (gameEvent.EndTime < DateTime.Now) {
                continue;
            }

            yield return new GameEvent(gameEvent);
        }
    }

    private static Lazy<T> Retrieve<T>(MetadataContext context, string key) where T : ServerTable {
        var result = new Lazy<T>(() => {
            ServerTableMetadata? row = context.Read(read => read.ServerTableMetadata.Find(key));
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

    // As Retrieve, but a missing row gives the fallback instead of throwing (the server that uses it says so at start).
    internal static Lazy<T> Retrieve<T>(MetadataContext context, string key, T fallback) where T : ServerTable {
        var result = new Lazy<T>(() => context.Read(read => read.ServerTableMetadata.Find(key))?.Table as T ?? fallback);

#if !DEBUG
        _ = result.Value;
#endif
        return result;
    }
}
