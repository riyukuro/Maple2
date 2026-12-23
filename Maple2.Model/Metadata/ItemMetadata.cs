using System.Numerics;
using Maple2.Model.Enum;

namespace Maple2.Model.Metadata;

public record ItemMetadata(
    int Id,
    string? Name,
    EquipSlot[] SlotNames,
    string Mesh,
    DefaultHairMetadata[] DefaultHairs,
    ItemMetadataLife Life,
    ItemMetadataProperty Property,
    ItemMetadataCustomize Customize,
    ItemMetadataLimit Limit,
    ItemMetadataSkill? Skill,
    ItemMetadataFunction? Function,
    ItemMetadataAdditionalEffect[] AdditionalEffects,
    ItemMetadataOption? Option,
    ItemMetadataMusic? Music,
    ItemMetadataHousing? Housing,
    ItemMetadataInstall? Install,
    ItemMetadataDecal? Decal = null,
    ItemMetadataCap? Cap = null,
    ItemMetadataClientOption? ClientOption = null) : ISearchResult;

public record ItemMetadataLife(
    long ExpirationDuration,
    long ExpirationTimestamp,
    int ExpirationType = 0, // life expirationType: 1 weeks, 2 months (ItemPeriod, commonfiles/itemdatastruct.cpp:809)
    int WeeksMonths = 0, // life numberOfWeeksMonths, as the data has it (0 is 1, as the client's tooltip counts it)
    string TermTag = "", // life termTag: the name of the TermTag term the item lasts to (ItemPeriod, itemdatastruct.cpp:811)
    long TermEnd = 0); // the end of the data's TermTag term of that name, read at ingest; 0 without one (Item.TermExpiry)

public record ItemMetadataProperty(
    bool IsSkin,
    int SkinType, // 99 = Template
    int SlotMax,
    int Type,
    int SubType,
    string Category,
    string BlackMarketCategory,
    ItemTag Tag,
    int Group,
    int Collection,
    int GearScore,
    int PetId,
    int Ride,
    int TradableCount,
    int TradableCountDeduction,
    int RepackCount,
    int RepackConsumeCount,
    int[] RepackScrollIds,
    bool DisableDrop,
    int SocketId,
    bool IsFragment,
    int[] SetOptionIds,
    long[] SellPrices,
    long[] CustomSellPrices,
    int ShopId,
    int LimitBreakMaxLevel) {
    // The item xml's fusion element, attribute fusionable (client itemdatastruct.cpp:1559, default 0).
    // Null in a row that was ingested before this field existed: such a row is not judged.
    public bool? Fusionable { get; init; }
    // The item xml's property moveDisable (client itemdatastruct.cpp:1158) while the feature ItemStoreMoveDisable01
    // is on: only the character that put the item into the storage takes it out again.
    public bool MoveDisable { get; init; }
    // Set at ingest when MS2_PLAYED_CLIENT_XML names the pack of the played client and that pack has no item data
    // for this id (PlayedClientItems). The client reads an item packet into an item object even when it finds no
    // item data for the id and then dereferences the missing data (CItem::ReadFromStream, commonfiles/item.cpp:2655,
    // after CItem::FUN_140523c40 failed, item.cpp:2760), so the server creates no such item (PlayedClientItems.CanCreate).
    // False when the option is not set; the JSON store omits false values, so the default must be false.
    public bool NotInPlayedClient { get; init; }
    // The property element's iconCode (CItemData, commonfiles/itemdata.cpp:344): a maid recipe's WorkbenchType names
    // the cubes that serve as its workbench by it. Null in a row ingested before this field existed.
    public int? IconCode { get; init; }
    // The property element's rank (CItemData::GetRank, 0: none), the rarity a maid recipe ingredient that is not
    // equipment must have. Null in a row ingested before this field existed.
    public int? Rank { get; init; }
    // Set at ingest when MS2_PLAYED_CLIENT_XML names the pack of the played client: that client's own nonzero
    // rank for the id (PlayedClientItems.Ranks), which it takes as the rarity of every copy it is sent
    // (CItem::FUN_140523c40, commonfiles/item.cpp). It can differ from Rank, the server pack's. Null without a
    // played client or when the client has no single nonzero rank: the packet rarity is shown then.
    public int? ClientRank { get; init; }
    // The property element's survival (1 on the 44 items of the survival match). The client never reads it
    // (ItemProperty::Load, commonfiles/itemdatastruct.cpp:1122); the server's survival item rules do (SurvivalItemRules).
    public bool Survival { get; init; }
    // The property element's remakeDisable (ItemProperty::Load, commonfiles/itemdatastruct.cpp:1133): no remake scroll
    // (FUN_140616170, itemremakescrolldata.cpp:292, error 7) and no attribute change (CItem::FUN_1405264c0 and
    // FUN_140526670, item.cpp:1862 and :1903) takes the item. False in a row ingested before this field existed.
    public bool RemakeDisable { get; init; }
    // The gem data id of a badge: the id the client's gem of the badge's type looks its row up by, which the item
    // packet's gem block carries (CItemGem::vfunc_4, commonfiles/itemgem.cpp:1004-1014, CreateGem(type, id)). The
    // client takes it from its own item data's <property param1> (CItemData::GetParam1, itemdata.cpp:348 and :517;
    // ItemPreview::CreatePreviewItem, client/ms2/itempreview.cpp:249): with a played client its value
    // (PlayedClientItems.GemIds), else the data pack's <gem property>. A fishing rod badge names its rod there
    // (CGemFishing::GetDataId, itemgem.cpp:784), not the item id. Null without one or in a row ingested before this
    // field existed: the badge sends its item id then (Item.WriteTo).
    public int? GemId { get; init; }
}

public record ItemMetadataCustomize(
    int ColorPalette,
    int DefaultColorIndex) {
    // What the client lets a player set on this item (LookRules). Null in a row ingested before this field existed, and
    // when the ingest did not read the data of the client that is played: nothing is refused by it then.
    public ItemMetadataLook? Look { get; init; }
}

// The <customize> flags and the first slot of an item's model in the client's own data (ItemModelHead::Load,
// commonfiles/itemdatastruct.cpp:924-957). FreeColor: colors outside the palette may be mixed (customize color="1").
public record ItemMetadataLook(
    int ColorPalette,
    bool FreeColor) {
    public HairLook? Hair { get; init; }
    public DecalLook? Decal { get; init; }
    public CapLook? Cap { get; init; }
}

// A <scale> of a slot: the ends of its slider and the values a new item is given one of. The values are the client's own
// also where one lies outside the slider's ends (hair 10200258, makeup 10400128).
public record LookSize(float Min, float Max, float[] Values);

// Sizes: of the back and the front part (one list: both parts take it). Places: each <custom> of the parts that have one.
// Movable: the parts can be dragged over the hair.
public record HairLook(LookSize[] Sizes, LookPlace[] Places, bool Movable);

// Size: null without a <scale>. Places: X and Y of a preset, Z its angle. Movable, Turnable: dragged over the face, turned.
public record DecalLook(LookSize? Size, Vector3[] Places, bool Movable, bool Turnable);

// TurnMin, TurnMax: the ends of its <userrotation> rows per axis, 0 for an axis without one. Attach: the hat is put
// anywhere on the hair.
public record CapLook(LookSize? Size, LookPlace[] Places, Vector3[] Turns, Vector3 TurnMin, Vector3 TurnMax, bool Attach);

public record LookPlace(Vector3 Position, Vector3 Rotation);

public record ItemMetadataLimit(
    Gender Gender,
    int Level,
    TransferType TransferType, // [0-7]
    int TradeMaxRarity,
    bool ShopSell,
    bool EnableBreak,
    bool EnableEnchant,
    bool EnableMeretMarket,
    bool EnableSocketTransfer,
    bool RequireVip,
    bool RequireWedding,
    int GlamorForgeCount,
    JobCode[] JobLimits,
    JobCode[] JobRecommends,
    bool RequirePcBang = false, // <PCBang PCBang="1"/>, client ItemData::IsPCBangItem
    JobCode[]? DisableJobLimits = null); // <limit disableJobLimit="..."/>: jobs refused whatever JobLimits says

public record ItemMetadataSkill(
    int Id,
    short Level,
    int WeaponId,
    short WeaponLevel);

public record ItemMetadataFunction(
    ItemFunction Type,
    string Name,
    string Parameters,
    bool OnlyShadowWorld);

public record ItemMetadataAdditionalEffect(
    int Id,
    short Level,
    bool PickUpEffect);

public record ItemMetadataOption(
    int StaticId,
    ItemOptionMakeType StaticType,
    int RandomId,
    ItemOptionMakeType ItemOptionType,
    int ConstantId,
    ItemOptionMakeType ConstantType,
    int LevelFactor,
    int PickId);

// The option fields the client reads of the item (ClientItemOptions): its constantID and randomID codes of the client's
// item option tables (ClientItemOptionTable), the option level the item formula takes (OptionLevelFactor, else
// OptionLevel: CItemData's effective level factor), the equip subtype and whether the item is a pet (the random code
// of a pet comes from its rarity). Null when the data has no client item options for it.
public record ItemMetadataClientOption(
    int ConstantId,
    int RandomId,
    int OptionLevel,
    int OptionLevelFactor,
    int EquipSubtype,
    bool Pet) {
    public int LevelFactor => OptionLevelFactor == 0 ? OptionLevel : OptionLevelFactor;
}

public record ItemMetadataMusic(
    int PlayCount,
    int MasteryValue,
    int MasteryValueMax,
    bool IsCustomNote,
    int NoteLengthMax,
    string FileName,
    int PlayTime);

public record ItemMetadataHousing(
    int TrophyId,
    int TrophyLevel,
    int InteriorLevel,
    HousingCategory HousingCategory,
    bool IsNotAllowedInBlueprint,
    int MaidId = 0, // <maid maidID>: the maid the furnishing places (MaidTable), 0 for other furnishings
    int Filter = 100, // <housing filter>, 100 when not given as in the client (citemdata.h:255): the key a SaleHousing event's rows name (EventSaleRules.HousingPrice)
    int CategoryIndex = 10000 // <housing categoryIndex>, 10000 when not given as in the client (citemdata.h:210): the UgcCubeCategoryTable row of the cube lock
);

public record ItemMetadataInstall(
    bool IsSolidCube,
    int FunctionId,
    int ObjectCubeId,
    bool IndoorPortal,
    MapAttribute MapAttribute);

// The decal block of an item model with an FD slot (CharacterDecalData::Read @0x1401e4090, characterdecaldata.cpp:28-43:
// its <custom> rows) and the values of its first slot's first <scale> (ModelFloatList::Load @0x140544b70, itemdatastruct.cpp).
// A new makeup item starts from them (Item.DecalDefault). Null for an item without an FD slot.
public record ItemMetadataDecal(
    DecalCustomMetadata[] Customs,
    float[] Scales);

// A <custom> of a decal: its position's x and y and its rotation's z, the decal's angle (CDecalExtraData::vfunc_4).
public record DecalCustomMetadata(float X, float Y, float Angle);

// The first model slot of an item whose first slot is CP, as a new cap takes its values from it (CCapExtraData::vfunc_4
// @0x14059b580, commonfiles/itemextradata.cpp:735-761): the <custom> rows of the slot's first <asset> (ItemCustom: its
// position and rotation), the points its <userrotation> rows give (ModelPart load, itemdatastruct.cpp:332-360) and the
// values of the slot's first <scale> (ModelFloatList::Load). Null for an item whose first slot is not CP.
public record ItemMetadataCap(
    CapCustomMetadata[] Customs,
    Vector3[] Points,
    float[] Scales);

// A <custom> of a cap's first asset: its position and its rotation.
public record CapCustomMetadata(Vector3 Position, Vector3 Rotation);

public record DefaultHairMetadata(
    Vector3 BackPosition = default,
    Vector3 BackRotation = default,
    Vector3 FrontPosition = default,
    Vector3 FrontRotation = default,
    float MinScale = 0f,
    float MaxScale = 0f);
