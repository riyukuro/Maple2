using System.Text.Json.Serialization;

namespace Maple2.Model.Metadata;

public class TableMetadata {
    public required string Name { get; set; }
    public required Table Table { get; set; }

    protected bool Equals(TableMetadata other) {
        return Name == other.Name && Table.Equals(other.Table);
    }

    public override bool Equals(object? obj) {
        if (ReferenceEquals(null, obj)) return false;
        if (ReferenceEquals(this, obj)) return true;
        if (obj.GetType() != GetType()) return false;

        return Equals((TableMetadata) obj);
    }

    public override int GetHashCode() {
        return HashCode.Combine(Name, Table);
    }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "!")]
[JsonDerivedType(typeof(JobTable), typeDiscriminator: "job")]
[JsonDerivedType(typeof(ItemBreakTable), typeDiscriminator: "itembreak")]
[JsonDerivedType(typeof(ItemExtractionTable), typeDiscriminator: "itemextraction")]
[JsonDerivedType(typeof(ItemEnchantTransformTable), typeDiscriminator: "itemenchanttransform")]
[JsonDerivedType(typeof(CharacterAbilityTable), typeDiscriminator: "characterability")]
[JsonDerivedType(typeof(ClubBuffTable), typeDiscriminator: "clubbuff")]
[JsonDerivedType(typeof(UgcCubeCategoryTable), typeDiscriminator: "ugccubecategory")]
[JsonDerivedType(typeof(EnchantScrollRecipeTable), typeDiscriminator: "enchantscrollrecipe")]
[JsonDerivedType(typeof(FameTable), typeDiscriminator: "fame")]
[JsonDerivedType(typeof(DarkStreamTable), typeDiscriminator: "darkstream")]
[JsonDerivedType(typeof(ArcadeGameTable), typeDiscriminator: "arcadeGame")]
[JsonDerivedType(typeof(DungeonSeasonTable), typeDiscriminator: "dungeonseason")]
[JsonDerivedType(typeof(PetEvolutionTable), typeDiscriminator: "petevolution")]
[JsonDerivedType(typeof(PetExpTable), typeDiscriminator: "petexp")]
[JsonDerivedType(typeof(ReactorTable), typeDiscriminator: "reactor")]
[JsonDerivedType(typeof(GemstoneUpgradeTable), typeDiscriminator: "gemstoneupgrade")]
[JsonDerivedType(typeof(MagicPathTable), typeDiscriminator: "magicpath")]
[JsonDerivedType(typeof(InstrumentTable), typeDiscriminator: "instrument")]
[JsonDerivedType(typeof(InteractObjectTable), typeDiscriminator: "interactobject")]
[JsonDerivedType(typeof(ItemOptionConstantTable), typeDiscriminator: "itemoptionconstant")]
[JsonDerivedType(typeof(ItemOptionRandomTable), typeDiscriminator: "itemoptionrandom")]
[JsonDerivedType(typeof(ItemOptionStaticTable), typeDiscriminator: "itemoptionstatic")]
[JsonDerivedType(typeof(ItemOptionPickTable), typeDiscriminator: "itemoptionpick")]
[JsonDerivedType(typeof(ItemVariationTable), typeDiscriminator: "itemvariation")]
[JsonDerivedType(typeof(ClientItemOptionTable), typeDiscriminator: "clientitemoption")]
[JsonDerivedType(typeof(ItemEquipVariationTable), typeDiscriminator: "itemequipvariation")]
[JsonDerivedType(typeof(EnchantScrollTable), typeDiscriminator: "enchantscroll")]
[JsonDerivedType(typeof(ItemRemakeScrollTable), typeDiscriminator: "itemremakescroll")]
[JsonDerivedType(typeof(ItemRepackingScrollTable), typeDiscriminator: "itemrepackingscroll")]
[JsonDerivedType(typeof(LapenshardUpgradeTable), typeDiscriminator: "lapenshardupgrade")]
[JsonDerivedType(typeof(ItemSocketTable), typeDiscriminator: "itemsocket")]
[JsonDerivedType(typeof(ItemSocketScrollTable), typeDiscriminator: "itemsocketscroll")]
[JsonDerivedType(typeof(ItemExchangeScrollTable), typeDiscriminator: "itemexchangescroll")]
[JsonDerivedType(typeof(ChatStickerTable), typeDiscriminator: "chatsticker")]
[JsonDerivedType(typeof(MasteryRecipeTable), typeDiscriminator: "masteryrecipe")]
[JsonDerivedType(typeof(MasteryRewardTable), typeDiscriminator: "masteryreward")]
[JsonDerivedType(typeof(MasteryDifferentialFactorTable), typeDiscriminator: "masterydifferentialfactor")]
[JsonDerivedType(typeof(FishingRodTable), typeDiscriminator: "fishingrod")]
[JsonDerivedType(typeof(GuildTable), typeDiscriminator: "guild")]
[JsonDerivedType(typeof(PremiumClubTable), typeDiscriminator: "vip")]
[JsonDerivedType(typeof(IndividualItemDropTable), typeDiscriminator: "individualitemdrop")]
[JsonDerivedType(typeof(ColorPaletteTable), typeDiscriminator: "colorpalette")]
[JsonDerivedType(typeof(SetItemTable), typeDiscriminator: "setitem")]
[JsonDerivedType(typeof(DefaultItemsTable), typeDiscriminator: "defaultitems")]
[JsonDerivedType(typeof(MeretMarketCategoryTable), typeDiscriminator: "meretmarketcategory")]
[JsonDerivedType(typeof(ShopBeautyCouponTable), typeDiscriminator: "shopbeautycoupon")]
[JsonDerivedType(typeof(FurnishingShopTable), typeDiscriminator: "na/shop_*")]
[JsonDerivedType(typeof(GachaInfoTable), typeDiscriminator: "gacha_info")]
[JsonDerivedType(typeof(InsigniaTable), typeDiscriminator: "nametagsymbol")]
[JsonDerivedType(typeof(ExpTable), typeDiscriminator: "exp")]
[JsonDerivedType(typeof(CommonExpTable), typeDiscriminator: "commonexp")]
[JsonDerivedType(typeof(UgcDesignTable), typeDiscriminator: "ugc_design")]
[JsonDerivedType(typeof(LearningQuestTable), typeDiscriminator: "learningquest")]
[JsonDerivedType(typeof(PrestigeLevelAbilityTable), typeDiscriminator: "adventurelevelability")]
[JsonDerivedType(typeof(PrestigeLevelRewardTable), typeDiscriminator: "adventurelevelreward")]
[JsonDerivedType(typeof(PrestigeMissionTable), typeDiscriminator: "adventurelevelmission")]
[JsonDerivedType(typeof(BlackMarketTable), typeDiscriminator: "blackmarkettable")]
[JsonDerivedType(typeof(ChangeJobTable), typeDiscriminator: "changejob")]
[JsonDerivedType(typeof(ChapterBookTable), typeDiscriminator: "chapterbook")]
[JsonDerivedType(typeof(FieldMissionTable), typeDiscriminator: "fieldmission")]
[JsonDerivedType(typeof(WorldMapTable), typeDiscriminator: "worldmap")]
[JsonDerivedType(typeof(SurvivalSkinInfoTable), typeDiscriminator: "survivalskininfo")]
[JsonDerivedType(typeof(MapleSurvivalTable), typeDiscriminator: "maplesurvival")]
[JsonDerivedType(typeof(BannerTable), typeDiscriminator: "banner")]
[JsonDerivedType(typeof(WeddingTable), typeDiscriminator: "wedding*")]
[JsonDerivedType(typeof(MasteryUgcHousingTable), typeDiscriminator: "masteryugchousing")]
[JsonDerivedType(typeof(UgcHousingPointRewardTable), typeDiscriminator: "ugchousingpointreward")]
[JsonDerivedType(typeof(DungeonRoomTable), typeDiscriminator: "dungeonroom")]
[JsonDerivedType(typeof(DungeonRankRewardTable), typeDiscriminator: "dungeonrankreward")]
[JsonDerivedType(typeof(DungeonConfigTable), typeDiscriminator: "dungeonconfig")]
[JsonDerivedType(typeof(DungeonMissionTable), typeDiscriminator: "dungeonmission")]
[JsonDerivedType(typeof(DungeonRoundDataTable), typeDiscriminator: "dungeonrounddata")]
[JsonDerivedType(typeof(RewardContentTable), typeDiscriminator: "rewardcontent")]
[JsonDerivedType(typeof(SeasonDataTable), typeDiscriminator: "seasondata")]
[JsonDerivedType(typeof(SmartPushTable), typeDiscriminator: "smartpush")]
[JsonDerivedType(typeof(RankDuelGradeTable), typeDiscriminator: "rankduelgrade")]
[JsonDerivedType(typeof(IndividualArenaTable), typeDiscriminator: "individualarena")]
[JsonDerivedType(typeof(AutoActionTable), typeDiscriminator: "autoaction")]
[JsonDerivedType(typeof(MaidTable), typeDiscriminator: "maidproperty")]
[JsonDerivedType(typeof(FieldMetaTable), typeDiscriminator: "fieldmetadata")]
[JsonDerivedType(typeof(WeaponActionTable), typeDiscriminator: "weaponaction")]
[JsonDerivedType(typeof(QuestMaskNpcTable), typeDiscriminator: "questmasknpc")]
[JsonDerivedType(typeof(QuestMaskPortalTable), typeDiscriminator: "questmaskportal")]
[JsonDerivedType(typeof(InventoryTabNameTable), typeDiscriminator: "inventorytabname")]
[JsonDerivedType(typeof(GuildRankNameTable), typeDiscriminator: "guildrankname")]
[JsonDerivedType(typeof(UserConditionEventTable), typeDiscriminator: "userconditionevent")]
[JsonDerivedType(typeof(PaybackTable), typeDiscriminator: "payback")]
[JsonDerivedType(typeof(MentoringConfigTable), typeDiscriminator: "mentoringconfig")]
[JsonDerivedType(typeof(SkillSetTable), typeDiscriminator: "skillset")]
[JsonDerivedType(typeof(SkillTierTable), typeDiscriminator: "skilltier")]
[JsonDerivedType(typeof(CubeTrapTable), typeDiscriminator: "cubetrap")]
[JsonDerivedType(typeof(ItemNameTable), typeDiscriminator: "itemname")]
public abstract record Table;
