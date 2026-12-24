using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

// What KMS2 answers a cube edit on a cell that is taken (ResponseCube 10 and 15 with an error).
public static class CubeEditRules {
    // A place on a taken cell is refused with s_ugcmap_create_on_non_empty_area (2); a replace by the item
    // that is on the cell with s_ugcmap_cant_replace_same_cube (53). existingItemId is null for a free cell.
    public static UgcMapError Taken(bool isReplace, int? existingItemId, int itemId) {
        if (existingItemId == null) {
            return UgcMapError.s_ugcmap_ok;
        }
        if (!isReplace) {
            return UgcMapError.s_ugcmap_create_on_non_empty_area;
        }
        return existingItemId == itemId ? UgcMapError.s_ugcmap_cant_replace_same_cube : UgcMapError.s_ugcmap_ok;
    }

    // A place outside the home's build space (the client checks none of it, so the error is the server's choice): a
    // cell outside the planar area, X and Y in (-area, 0] and Z at 0 or above, gets s_ugcmap_area_limit (44); a cell
    // above the build height, Z over height, s_ugcmap_height_limit (43). Both were 44 before.
    public static UgcMapError HomeBounds(int x, int y, int z, int area, int height) {
        if (x > 0 || y > 0 || z < 0 || x <= -area || y <= -area) {
            return UgcMapError.s_ugcmap_area_limit;
        }
        return z > height ? UgcMapError.s_ugcmap_height_limit : UgcMapError.s_ugcmap_ok;
    }

    // Why this cube can never stand at this height inside a home: a home portal cube is for an outdoor plot, and a cube
    // that is not solid does not replace the floor. The place check and the bill of a layout ask the same.
    public static UgcMapError IndoorCube(ItemMetadataInstall install, int z) {
        if (install.IndoorPortal) {
            return UgcMapError.s_ugcmap_cant_be_created;
        }
        return z == 0 && !StandsOnGround(install) ? UgcMapError.s_ugcmap_cant_create_on_place : UgcMapError.s_ugcmap_ok;
    }

    // Whether the cube may take a ground cell.
    public static bool StandsOnGround(ItemMetadataInstall install) =>
        install.IsSolidCube || (install.MapAttribute is MapAttribute.water && Constant.AllowWaterOnGround);

    // An outdoor plot's height: a cell more than the plot's limit height above its ground tile gets
    // s_ugcmap_height_limit (43); it got s_ugcmap_area_limit (44).
    public static UgcMapError PlotHeight(float aboveGround, int limitHeight) =>
        aboveGround > limitHeight ? UgcMapError.s_ugcmap_height_limit : UgcMapError.s_ugcmap_ok;

    // A cube the builder may not place yet: s_ugcmap_cube_lock (88), which the client shows before it sends the place
    // (Unk_PCCubeCraft::ConfirmPlacement, cubecraft_2.cpp:954; MyPC::FUN_1415302e0, mypc.cpp:4446). The client locks a
    // cube whose trophy grade (housing trophyID, trophyLevel) is not cleared: its own in its home or on a plot, the home
    // owner's (ResponseCube 0x37) for a build helper. A cube of a meret price is never locked: the client's housing
    // priceCount is the shop_UGCAll/shop_Maid ugcHousingMoneyType (ItemHousing::LoadXml, itemdatastruct.cpp:1465,
    // CPriceTable::LoadHousing), the FurnishingShopTable money type here, 1 for an item without a row. A trophyLevel
    // of 0 (IsGradeCleared(id, 0): any grade cleared) is the server's grade 0 too; no KR housing row has one (all 334
    // trophy rows give level 1 to 9). cleared is the trophy owner's.
    // While feature HousingLevelhurdle (id 219, 0xdb; off in the KR and NA feature.xml) is on, the client also locks a
    // cube whose housing interiorLevel is above the housing level: its own in its home or on a plot (ResponseCube 0x27),
    // the home owner's (0x37) for a build helper. hurdleLevel is that level while the feature is on, else null.
    // For a builder's own build the client also locks a cube whose category (housing categoryIndex) needs a housing
    // level above it (UGCCubeCategoryTable requireHousingLevel); a category with no row is no lock. A helper's check
    // has no category step (it tests the interior level a second time). categoryLevel is that row's level for an own
    // build, else null.
    public const string LevelHurdleFeature = "HousingLevelhurdle";

    public static UgcMapError CubeLock(ItemMetadataHousing? housing, FurnishingCurrencyType? currency, Func<int, int, bool> cleared,
                                       long? hurdleLevel = null, int? categoryLevel = null) {
        if (housing == null || currency == FurnishingCurrencyType.Meret) {
            return UgcMapError.s_ugcmap_ok;
        }
        if (hurdleLevel != null && (housing.InteriorLevel > hurdleLevel || categoryLevel > hurdleLevel)) {
            return UgcMapError.s_ugcmap_cube_lock;
        }
        if (housing.TrophyId > 0 && !cleared(housing.TrophyId, housing.TrophyLevel)) {
            return UgcMapError.s_ugcmap_cube_lock;
        }
        return UgcMapError.s_ugcmap_ok;
    }

    // The plot group's count limits on a place (client CubeMapInformationService FUN_1410d27c0,
    // cubemapinformationservice_3.cpp:4603). The client counts a group's cubes of each kind and allows one more only
    // while the limit is above 0 and above the count:
    // - a house (item type 6, subtype 4: CItemData::FUN_14053d940) counts against installableBuildingCount (45);
    // - a trigger tool (FunctionUI TriggerTool) against triggerCount (75);
    // - an installed npc (ControlType InstallNPC, IsInstallNpcControlType) against installNpcCount (99).
    // The maid count needs an item of type 6 and subtype 7 (CItemData::GetMaidId); no KMS2 item is one (the maids are
    // subtype 5), so maidCount never refuses. others are the plot's other cubes, without one a replace removes.
    public static UgcMapError GroupLimit(UgcMapGroup.Limits limit, ItemMetadata item, FunctionCubeMetadata? function,
                                         IEnumerable<(ItemMetadata Item, FunctionCubeMetadata? Function)> others) {
        (Func<ItemMetadata, FunctionCubeMetadata?, bool> kind, int max, UgcMapError error)[] limits = [
            (IsHouse, limit.InstallBuilding, UgcMapError.s_ugcmap_building_count),
            ((_, f) => f is { TriggerTool: true }, limit.Trigger, UgcMapError.s_ugcmap_trigger_count),
            ((_, f) => f?.ControlType == InteractCubeControlType.InstallNPC, limit.InstallNpc, UgcMapError.s_ugcmap_installnpc_count),
        ];
        foreach ((Func<ItemMetadata, FunctionCubeMetadata?, bool> kind, int max, UgcMapError error) in limits) {
            if (!kind(item, function)) {
                continue;
            }
            int count = others.Count(other => kind(other.Item, other.Function));
            if (max <= 0 || count >= max) {
                return error;
            }
        }
        return UgcMapError.s_ugcmap_ok;
    }

    // A template cube (an item with a ucc mesh, CItemData::HasCubeTextureMesh) placed without a template look, or with
    // a look of id 0 (CubeItemInfo::FUN_1408b3860), is refused with s_err_ugcmap_cant_build_empty_ugc (98)
    // (Unk_PCCubeCraft::ConfirmPlacement, cubecraft_2.cpp:964-972).
    public static UgcMapError EmptyTemplate(string mesh, long? templateId) =>
        !string.IsNullOrEmpty(mesh) && templateId is null or 0 ? UgcMapError.s_err_ugcmap_cant_build_empty_ugc : UgcMapError.s_ugcmap_ok;

    // Whether a placed cube may carry this template: from a storage stack only that stack's design (by url), and
    // a cube not from storage (a buy) no design at all. A template without a url (a blank mesh item) is no design.
    public static bool SameDesign(Item? stack, UgcItemLook? template) =>
        MaidRules.DesignKey(template?.Url) == MaidRules.DesignKey(stack?.Template?.Url);

    private static bool IsHouse(ItemMetadata item, FunctionCubeMetadata? _) => item.Property.Type == 6 && item.Property.SubType == 4;
}
