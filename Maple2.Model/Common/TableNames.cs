namespace Maple2.Model.Common;

public static class TableNames {
    // Common table names
    public const string CHAT_EMOTICON = "chatemoticon.xml";
    public const string DEFAULT_ITEMS = "defaultitems.xml";
    public const string ITEM_BREAK_INGREDIENT = "itembreakingredient.xml";
    public const string ITEM_GEMSTONE_UPGRADE = "itemgemstoneupgrade.xml";
    public const string ITEM_EXTRACTION = "itemextraction.xml";
    public const string ITEM_ENCHANT_TRANSFORM = "itemenchanttransform.xml";
    public const string CHARACTER_ABILITY = "characterability.xml";
    public const string CLUB_BUFF = "clubbuff.xml";
    public const string UGC_CUBE_CATEGORY = "ugccubedefaultcategory.xml";
    public const string ENCHANT_SCROLL_RECIPE = "enchantscrollrecipe.xml";
    public const string FAME = "famepickmethod.xml";
    public const string DARK_STREAM = "darkstream.xml";
    public const string ARCADE_GAME = "arcadegame.xml";
    public const string PET_EVOLUTION = "petevolution.xml";
    public const string PET_EXP = "petexp.xml";
    public const string REACTOR = "reactor.xml";
    public const string JOB = "job.xml";
    public const string MAGIC_PATH = "magicpath.xml";
    public const string INSTRUMENT_CATEGORY_INFO = "instrumentcategoryinfo.xml";
    public const string INTERACT_OBJECT = "interactobject*.xml";
    public const string ITEM_LAPENSHARD_UPGRADE = "itemlapenshardupgrade.xml";
    public const string ITEM_SOCKET = "itemsocket.xml";
    public const string MASTERY_RECIPE = "masteryreceipe.xml";
    public const string MASTERY = "mastery.xml";
    public const string MASTERYT_DIFFERENTIAL_FACTOR = "masterydifferentialfactor.xml";
    public const string GUILD = "guild*.xml";
    public const string VIP = "vip*.xml";
    public const string COLOR_PALETTE = "colorpalette.xml";
    public const string MERET_MARKET_CATEGORY = "meretmarketcategory.xml";
    public const string SHOP_BEAUTY_COUPON = "shop_beautycoupon.xml";
    public const string SHOP_FURNISHING = "na/shop_*.xml";
    public const string GACHA_INFO = "gacha_info.xml";
    public const string NAME_TAG_SYMBOL = "nametagsymbol.xml";
    public const string EXP = "exp*.xml";
    public const string COMMON_EXP = "commonexp.xml";
    public const string UGC_DESIGN = "ugcdesign.xml";
    public const string MASTERY_UGC_HOUSING = "masteryugchousing.xml";
    public const string UGC_HOUSING_POINT_REWARD = "ugchousingpointreward.xml";
    public const string LEARNING_QUEST = "learningquest.xml";
    public const string BLACK_MARKET_TABLE = "blackmarkettable.xml";
    public const string CHANGE_JOB = "changejob.xml";
    public const string CHAPTER_BOOK = "chapterbook.xml";
    public const string FIELD_MISSION = "fieldmission.xml";
    public const string WORLD_MAP = "newworldmap.xml";
    public const string SURVIVAL_SKIN_INFO = "maplesurvivalskininfo.xml";
    public const string MAPLE_SURVIVAL = "na/maplesurvival.xml";
    public const string BANNER = "banner.xml";
    public const string WEDDING = "wedding*.xml";
    public const string REWARD_CONTENT = "rewardcontent*.xml";
    public const string SEASON_DATA = "seasondata*.xml";
    public const string SMART_PUSH = "smartpush.xml";
    public const string RANK_DUEL_GRADE = "pvprankingduelmode.xml";
    public const string INDIVIDUAL_ARENA = "individualarena.xml";
    public const string AUTO_ACTION = "autoactionpricepackage.xml";

    // Prestige / Adventure
    public const string PRESTIGE_LEVEL_ABILITY = "adventurelevelability.xml";
    public const string PRESTIGE_LEVEL_REWARD = "adventurelevelreward.xml";
    public const string PRESTIGE_MISSION = "adventurelevelmission.xml";

    // Fishing
    public const string FISHING_ROD = "fishingrod.xml";

    // Scrolls
    public const string ENCHANT_SCROLL = "enchantscroll.xml";
    public const string ITEM_REMAKE_SCROLL = "itemremakescroll.xml";
    public const string ITEM_REPACKING_SCROLL = "itemrepackingscroll.xml";
    public const string ITEM_SOCKET_SCROLL = "itemsocketscroll.xml";
    public const string ITEM_EXCHANGE_SCROLL = "itemexchangescrolltable.xml";

    // Item Options
    public const string ITEM_OPTION_CONSTANT = "itemoptionconstant.xml";
    public const string ITEM_OPTION_RANDOM = "itemoptionrandom.xml";
    public const string ITEM_OPTION_STATIC = "itemoptionstatic.xml";
    public const string ITEM_OPTION_PICK = "itemoptionpick.xml";
    public const string ITEM_OPTION_VARIATION = "itemoptionvariation.xml";
    public const string ITEM_OPTION_VARIATION_ACC = "itemoptionvariation_acc.xml";
    // The client's option tables (ClientItemOptionTable); not a file name of the data.
    public const string CLIENT_ITEM_OPTION = "client-itemoption";
    public const string ITEM_OPTION_VARIATION_ARMOR = "itemoptionvariation_armor.xml";
    public const string ITEM_OPTION_VARIATION_PET = "itemoptionvariation_pet.xml";
    public const string ITEM_OPTION_VARIATION_WEAPON = "itemoptionvariation_weapon.xml";

    // Set Items
    public const string SET_ITEM = "setitem*.xml";

    // Dungeon
    public const string DUNGEON_ROOM = "dungeonroom.xml";
    public const string DUNGEON_RANK_REWARD = "dungeonrankreward.xml";
    public const string DUNGEON_CONFIG = "dungeonconfig.xml";
    public const string DUNGEON_SEASON = "dungeonseason.xml";
    public const string DUNGEON_MISSION = "dungeonmission.xml";
    public const string DUNGEON_ROUND_DATA = "dungeonrounddata.xml";

    // Housing
    public const string MAID_PROPERTY = "maidproperty.xml";

    // Field
    public const string FIELD_METADATA = "fieldmetadata.xml";
    public const string WEAPON_ACTION = "weaponaction.xml";
    public const string QUEST_MASK_NPC = "questmasknpc.xml";
    public const string QUEST_MASK_PORTAL = "questmaskportal.xml";

    // Game events
    public const string USER_CONDITION_EVENT = "userconditionevent.xml";
    public const string PAYBACK = "paybacktable.xml";
    public const string MENTORING_CONFIG = "mentoringconfig.xml";

    // Skills
    public const string SKILL_SET = "skillset.xml";
    public const string SKILL_TIER = "itemoptionskilltier.xml";
    // The object data's trap and npc cubes (object/<id>.xml), not a table file.
    public const string CUBE_TRAP = "cubetrap";

    // Strings (string/<language>/)
    public const string STRING_COMMON = "stringcommon.xml";
    // The default guild rank names, from the same file (a table row of its own).
    public const string GUILD_RANK_NAMES = "stringcommon.xml/guildgrade";
    // The items' names in the players' languages (ItemNameTable).
    public const string ITEM_NAMES = "itemname.xml";

    public static readonly Dictionary<string, string> ItemOptionVariationTableNames = new Dictionary<string, string> {
        { "acc", ITEM_OPTION_VARIATION_ACC },
        { "armor", ITEM_OPTION_VARIATION_ARMOR },
        { "pet", ITEM_OPTION_VARIATION_PET },
        { "weapon", ITEM_OPTION_VARIATION_WEAPON },
    };
}
