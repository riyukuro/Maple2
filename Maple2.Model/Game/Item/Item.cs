using System.Numerics;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Model.Game;

public class Item : IByteSerializable, IByteDeserializable {
    public readonly ItemMetadata Metadata;
    public readonly InventoryType Inventory;
    public readonly ItemType Type;

    public long Uid { get; init; }
    public int Rarity { get; set; } // set: a pet evolution raises it in place (PetHandler)
    public short Slot = -1;
    public ItemGroup Group = ItemGroup.Default;

    public int Id => Metadata.Id;
    public int Amount;

    public long CreationTime;
    public long ExpiryTime;

    public int TimeChangedOption;
    public int RemainUses;
    public bool IsLocked;
    public long UnlockTime;
    public short GlamorForges;
    public int GachaDismantleId;
    // Not saved: the drop row (isAnnounce) asks for a world announcement when this item comes out of an item box.
    public bool AnnounceOnOpen;

    public ItemAppearance? Appearance;
    public ItemStats? Stats;
    public ItemEnchant? Enchant;
    public ItemLimitBreak? LimitBreak;

    public ItemTransfer? Transfer;
    public ItemSocket? Socket;
    public ItemCoupleInfo? CoupleInfo;
    public ItemBinding? Binding;

    #region Special Types
    public UgcItemLook? Template;
    public ItemBlueprint? Blueprint;
    public ItemPet? Pet;
    public ItemCustomMusicScore? Music;
    public ItemBadge? Badge;
    #endregion

    public Item(ItemMetadata metadata, int rarity = 1, int amount = 1, bool initialize = true) {
        Metadata = metadata;
        Rarity = ClientRarity(metadata, rarity);
        Amount = amount;
        Inventory = Metadata.Inventory();
        Type = new ItemType(metadata.Id);

        // Skip initialization of fields, this is done if we will initialize separately.
        if (!initialize) {
            return;
        }

        GlamorForges = (short) Metadata.Limit.GlamorForgeCount;
        Appearance = CreatedAppearance(Metadata, Random.Shared);

        Transfer = new ItemTransfer(TransferFlagOf(Metadata, Rarity), TradesOf(Metadata));
        Enchant = new ItemEnchant();

        ExpiryTime = GetExpiryTime();

        if (Metadata.Music != null) {
            RemainUses = Metadata.Music.PlayCount;
        }

        FillSubType();
    }

    // The client reads an item's ugc, pet, music or gem block by the item's data (CItem::ReadFromStream,
    // commonfiles/item.cpp), the server writes the one it holds. A row stored without one (the db row's SubType
    // empty) gets the block its data asks for, so the item is written in the layout the client reads; a row
    // that holds one keeps it.
    public void FillSubType() {
        if (Template != null || Blueprint != null || Pet != null || Music != null || Badge != null) {
            return;
        }
        if (Metadata.Mesh != string.Empty || Metadata.Property.Type == 22) {
            Template = new UgcItemLook();
            Blueprint = new ItemBlueprint();
        } else if (Inventory == InventoryType.Pets) {
            Pet = new ItemPet();
        } else if (Metadata.Music?.IsCustomNote == true) {
            Music = new ItemCustomMusicScore();
        } else if (Inventory == InventoryType.Badge) {
            Badge = new ItemBadge(Id);
        }
    }

    // newRow: the copy has no uid, so adding it makes a row of its own (a piece split off an item).
    public Item Clone(bool newRow = false) {
        return new Item(Metadata, Rarity, Amount, false) {
            Uid = newRow ? 0 : Uid,
            CreationTime = CreationTime,
            ExpiryTime = ExpiryTime,
            TimeChangedOption = TimeChangedOption,
            RemainUses = RemainUses,
            IsLocked = IsLocked,
            UnlockTime = UnlockTime,
            GlamorForges = GlamorForges,
            GachaDismantleId = GachaDismantleId,
            Appearance = Appearance?.Clone(),
            Stats = Stats?.Clone(),
            Enchant = Enchant?.Clone(),
            LimitBreak = LimitBreak?.Clone(),
            Transfer = Transfer?.Clone(),
            Socket = Socket?.Clone(),
            CoupleInfo = CoupleInfo?.Clone(),
            Binding = Binding?.Clone(),
            Template = Template?.Clone(),
            Blueprint = Blueprint?.Clone(),
            Pet = Pet?.Clone(),
            Music = Music?.Clone(),
            Badge = Badge?.Clone(),
        };
    }

    public Item Mutate(ItemMetadata metadata, int? rarity = null) {
        return new Item(metadata, rarity ?? Rarity, Amount, false) {
            Uid = Uid,
            CreationTime = CreationTime,
            ExpiryTime = ExpiryTime,
            TimeChangedOption = TimeChangedOption,
            RemainUses = RemainUses,
            IsLocked = IsLocked,
            UnlockTime = UnlockTime,
            GlamorForges = GlamorForges,
            GachaDismantleId = GachaDismantleId,
            Appearance = Appearance,
            Stats = Stats,
            Enchant = Enchant,
            LimitBreak = LimitBreak,
            Transfer = Transfer,
            Socket = Socket,
            CoupleInfo = CoupleInfo,
            Binding = Binding,
            Template = Template,
            Blueprint = Blueprint,
            Pet = Pet,
            Music = Music,
            Badge = Badge,
        };
    }

    // The transfer rule an item of this data is made with at this rarity. KMS2 sends a gem at rank 4 with this rule's
    // flag at 4: bind-on-loot gems as 8 (bind, no trade bit) and untradeable ones as 0.
    public static TransferFlag TransferFlagOf(ItemMetadata metadata, int rarity) {
        if (ClientVersion.IsGms2) {
            return GlobalTransferFlagOf(metadata, rarity);
        }
        bool zeroTrades = metadata.Property.TradableCount <= 0;
        bool belowRarity = rarity < metadata.Limit.TradeMaxRarity;
        switch (metadata.Limit.TransferType) {
            case TransferType.Tradable:
                // ComputeRule gives type 0 the trade bit (4) at every rarity, with no trade count and no rarity. KMS2
                // sends every unbound tradable record as 4 from build 2506, also at the item's trade max rarity and
                // above, with or without a pack row trade count, and also with the count at 0 (11600126, rarity 4:
                // 16 in build 2502, 4 with trades left or none in builds 2506-2522). So a tradable copy is always
                // tradeable here, the trades left are only the count, and the server never limits it.
                return TransferFlag.Trade | TransferFlag.Split;
            case TransferType.Untradeable:
                // ComputeRule gives type 1 no bit at all, whatever trades its pack row lists (50600248, rarity 4:
                // rule 0, count 0).
                return TransferFlag.None;
            case TransferType.BindOnEquip:
                // CItemTransfer::ComputeRule (itemsocketsystemutil.cpp:3097-3124) gives type 3 bind and limited trade
                // (0x18) at every rarity. KMS2 sends every unbound bind-on-equip record so (24; rarity 1-5, builds
                // 2497-2549), also those whose pack row has no trades (rarity 4-5, with 1 trade).
                return TransferFlag.Bind | TransferFlag.LimitTrade;
            case TransferType.BindOnTrade:
                // ComputeRule gives type 5 limited trade only (0x10), with no bind bit, and KMS2 sends every unbound
                // bind-on-trade record as 16 (rarity 1-5, builds 2497-2549), also those whose pack row has no trades.
                return TransferFlag.LimitTrade;
            case TransferType.BindOnLoot:
            case TransferType.BindOnUse:
            case TransferType.BindPet: // summon/enchant/reroll
                var result = TransferFlag.Bind;
                if (zeroTrades) {
                    if (belowRarity) {
                        result |= TransferFlag.Trade | TransferFlag.Split;
                    }
                } else {
                    result |= TransferFlag.LimitTrade;
                }
                return result;
            case TransferType.BlackMarketOnly:
                // KMS2 sends every black-market-only item as 4, whatever its rarity (TradeMaxRarity 4, rarity 4: 1306
                // items of 20 ids across builds 2502-2549).
                return TransferFlag.Trade;
            default:
                return TransferFlag.None;
        }
    }

    // The global client's CItemTransfer::ComputeRule (itemsocketsystemutil.cpp, 0x140635ae0) limits a trade by the item's
    // rarity and its trade count, where KMS2's goes by the transfer type alone: free trade is for a rarity below the
    // trade limit, a trade count gives that many trades, and Split goes with free trade below the limit. The global
    // server sent the same rules (6, 16, 24 and 0 on recorded items).
    private static TransferFlag GlobalTransferFlagOf(ItemMetadata metadata, int rarity) {
        bool counted = metadata.Property.TradableCount > 0;
        bool belowRarity = rarity < metadata.Limit.TradeMaxRarity;
        const TransferFlag free = TransferFlag.Trade | TransferFlag.Split;
        TransferFlag limited = counted ? TransferFlag.LimitTrade : TransferFlag.None;
        return metadata.Limit.TransferType switch {
            TransferType.Tradable => belowRarity ? free : limited,
            TransferType.Untradeable => limited,
            TransferType.BindOnLoot or TransferType.BindOnEquip or TransferType.BindOnUse or TransferType.BindOnTrade or TransferType.BindPet =>
                TransferFlag.Bind | (belowRarity && !counted ? free : limited),
            TransferType.BlackMarketOnly => belowRarity ? free : counted ? TransferFlag.LimitTrade : TransferFlag.Trade,
            _ => TransferFlag.None,
        };
    }

    // The trades a new item of this data starts with. CItemTransfer::InitFromItem (itemsocketsystemutil.cpp:2641-2658)
    // gives types 3 and 5 one trade (FUN_14053d800, itemdata.cpp:1026) and the other types none; a pack row's own
    // tradableCount stands when it has one. KMS2 sends bind-on-equip and bind-on-trade items whose pack row has 0
    // trades with 1 (rarity 4-5, builds 2504-2532).
    public static int TradesOf(ItemMetadata metadata) {
        if (ClientVersion.IsGms2) {
            // The global client's InitFromItem takes the item's own count for every type.
            return Math.Max(0, metadata.Property.TradableCount);
        }
        if (metadata.Limit.TransferType == TransferType.Untradeable) {
            return 0;
        }
        if (metadata.Property.TradableCount > 0) {
            return metadata.Property.TradableCount;
        }
        return metadata.Limit.TransferType is TransferType.BindOnEquip or TransferType.BindOnTrade ? 1 : 0;
    }

    private long GetExpiryTime() {
#if DEBUG
        if (Metadata.Life.ExpirationTimestamp > 0) {
            return (long) (DateTime.Now.AddYears(1).ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds;
        }
#endif
        return MadeExpiry(Metadata.Life, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    // The expiry an item is made with: its fixed end date while that is ahead (FixedExpiry), else the end of its weeks
    // or months on the calendar (CalendarExpiry), else its usePeriod from now, else its term's end (TermExpiry: the end
    // of the TermTag term its life names, life.TermEnd), else none. An item of a past end date and a lifetime lasts
    // that lifetime. Every item made new (the constructor) takes it, whatever path makes it.
    public static long MadeExpiry(ItemMetadataLife life, long now, TimeZoneInfo? zone = null) {
        long fixedEnd = FixedExpiry(life.ExpirationTimestamp, now);
        if (fixedEnd > 0) {
            return fixedEnd;
        }
        if (life.ExpirationType is 1 or 2) {
            return CalendarExpiry(life.ExpirationType, life.WeeksMonths, now, zone ?? TimeZoneInfo.Local);
        }
        if (life.ExpirationDuration > 0) {
            return now + life.ExpirationDuration;
        }
        return TermExpiry(life.TermTag, life.TermEnd, now);
    }

    // The expiry an item of a term (life termTag) is made with: the end of the TermTag term of that name. The client
    // takes termTag as a period (CItemData::HasPeriod, itemdata.cpp:983; ItemPeriod, itemdatastruct.cpp:862) and its
    // tooltip shows that term's end as the item's end date, after usePeriod, the fixed date and the calendar
    // (ASTooltip::FUN_1409d6a40, astooltip.cpp:3137-3145, TermTagManagerCli::GetEndTime). Chosen here as FixedExpiry: a
    // term already ended when the item is made (both terms the item data names ended in 2022), or no term of that
    // name (termEnd 0), gives no expiry. The end is the data's term, read at ingest (ItemMetadataLife.TermEnd), not a
    // GM's change of the term on one channel, as the item outlives that.
    public static long TermExpiry(string termTag, long termEnd, long now) =>
        string.IsNullOrEmpty(termTag) ? 0 : FixedExpiry(termEnd, now);

    // An item of life expirationType 2 lasts to the last second of the month, the month it is made counting as the
    // first: KMS2 sends every one made in month M with numberOfWeeksMonths 2 to expire at the end of month M+1,
    // 23:59:59 KST (340 of 364 records across builds 2486-2549, made on any day of the month; the rest are rows of
    // other data). The tooltip says the same ("including the month it is got", s_item_end_time_tooltip_expirationtype_
    // monthly) and takes a count of 0 as 1 (astooltip.cpp:3123-3135). Type 1 counts weeks the same way. Chosen here
    // (no KMS2 record holds a weekly item): a week ends on the day before the server's weekly reset day
    // (Constant.ResetDay), 23:59:59. The calendar is the server's zone.
    public static long CalendarExpiry(int type, int count, long now, TimeZoneInfo zone) {
        int n = Math.Max(count, 1);
        DateTime local = TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime, zone);
        DateTime after;
        if (type == 2) {
            after = new DateTime(local.Year, local.Month, 1).AddMonths(n);
        } else {
            int toLastDay = ((int) Constant.ResetDay - 1 - (int) local.DayOfWeek + 14) % 7;
            after = local.Date.AddDays(toLastDay + 1 + 7 * (n - 1));
        }
        DateTime end = DateTime.SpecifyKind(after.AddSeconds(-1), DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(end, zone)).ToUnixTimeSeconds();
    }

    // The expiry an item of a fixed end date (life expirationTimestamp) is made with. Every such date in the item data
    // is past (the latest is 2020-03-01), and the client takes the expiry the server sends (CItem::IsExpired,
    // commonfiles/item.cpp:1303): an item made with one was expired from the start, so no price or deck took it (a
    // card game's coins, 30000536). Chosen here: a date already past when the item is made gives no expiry.
    public static long FixedExpiry(long timestamp, long now) => timestamp > now ? timestamp : 0;

    // Whether a stored expiry is its item's past fixed end date: a row made before FixedExpiry, expired from the start.
    public static bool HoldsPastFixedEnd(long stored, long timestamp, long now) =>
        stored > 0 && stored == timestamp && FixedExpiry(timestamp, now) == 0;

    // The expiry a cube goes back to storage with: its row's. A row of 0 for an item with a lifetime is a cube placed
    // before the rows kept the expiry; it takes a new item's, as it did then (null).
    public static long? KeptExpiry(ItemMetadata metadata, long expiryTime) =>
        expiryTime > 0 || metadata.Life is not { ExpirationDuration: > 0 } and not { ExpirationTimestamp: > 0 }
            and not { ExpirationType: 1 or 2 } and not { TermEnd: > 0 } ? expiryTime : null;

    // The expiry a stored item is loaded with. A row holding its item's past fixed end date loads with the expiry the
    // item is made with now (MadeExpiry), which its next save stores (the loaded values differ, so the row is not
    // seeded as saved).
    public static long LoadedExpiry(long stored, ItemMetadataLife life, long now) =>
        HoldsPastFixedEnd(stored, life.ExpirationTimestamp, now) ? MadeExpiry(life, now) : stored;

    // The rarity an item is made at when its source names none (a table row of grade 0, a mail or GM create). The
    // client's default rarity of an item id is its data's rank (GetItemRank, commonfiles/itemdata.cpp:2084: a shop's
    // held count, npcshopproductbase.cpp:475, and a maid ingredient's, manufacturemanager.cpp:310, count only that
    // rarity), so an item whose option constant is no rarity (a gem's is its own id) is made at its rank, not 1.
    // Chosen here: an option constant of 1 to 6 still gives the rarity (438 items whose rank differs from it, all
    // rank 1, keep the rarity the server made them at); an item of neither is made at 1.
    public static int DefaultRarity(ItemMetadata metadata) {
        if (metadata.Option?.ConstantId is > 0 and < 7) {
            return metadata.Option.ConstantId;
        }
        // The global client's item data names no rank, and its option table has rows of a gem for this grade only.
        if (ClientVersion.IsGms2 && metadata.Property.Type is 13) {
            return Constant.GemstoneGrade;
        }
        return metadata.Property.Rank is > 0 and < 7 ? metadata.Property.Rank.Value : 1;
    }

    // The rarity the server holds a copy of the item at. The client takes its item data's nonzero rank as the
    // rarity of every copy it is sent and ignores the packet's (CItem::FUN_140523c40, commonfiles/item.cpp, from the
    // bag list, CSceneStateGame::OnItemInventory); a copy held at another rarity is shown at the rank but fails every
    // test that sends or compares the server's rarity (an enchant's id and rank match of its fodder,
    // UIItemEnchantDialog FUN_1419c9260). So a made, loaded, cloned or mutated item takes the client's rank
    // (ClientRank, set at ingest from the played client) in place of the rarity it was given, and a stored row
    // takes it at load, which its next save stores. A pet keeps its own: the client sets a pet's rarity from the
    // pet update (CPetManager::OnPetItemDataUpdate, petmanager.cpp:956) and an evolution raises it.
    public static int ClientRarity(ItemMetadata metadata, int rarity) =>
        metadata.Property.ClientRank is > 0 and < 7 && metadata.Inventory() != InventoryType.Pets ? metadata.Property.ClientRank.Value : rarity;

    // The rarity a stored item is loaded with. A stackable item (a gem, a type 19 catalyst, a Chaos Onyx of constant 4)
    // stored at 1 was made before DefaultRarity or by the GM item command before it took the default, at 1; it loads at
    // its default rarity, which its next save stores, so it stacks with the copies made since and a gem upgrade that
    // takes it by id and rank counts it. Gear keeps its stored rarity: it is not stacked, and its 1 may be the one its
    // source named.
    public static int LoadedRarity(int stored, ItemMetadata metadata) =>
        stored == 1 && metadata.Property.SlotMax > 1 ? DefaultRarity(metadata) : stored;

    // The appearance class of the item: the client reads the extra floats of a decal, hair or cap by its own item data
    // (CItemData::CreateExtraData, itemdata.cpp:1430-1451), not by what is sent, and the model's first slot gives the
    // same class for every KR item the client has.
    public static ItemAppearance NewAppearance(ItemMetadata metadata, EquipColor color) =>
        metadata.SlotNames.FirstOrDefault(EquipSlot.Unknown) switch {
            EquipSlot.HR => new HairAppearance(color),
            EquipSlot.FD => new DecalAppearance(color),
            EquipSlot.CP => new CapAppearance(color),
            _ => new ItemAppearance(color),
        };

    // The appearance of a new item. The client makes an item's extra data when it makes the item (CItem::FUN_140523c40,
    // commonfiles/item.cpp:2772, through CItemData::CreateExtraData), and a makeup decal starts at its model's values
    // (DecalDefault) and a cap at its model's (CapDefault); the other classes start with their floats at 0 here.
    public static ItemAppearance CreatedAppearance(ItemMetadata metadata, Random random) {
        ItemAppearance appearance = NewAppearance(metadata, EquipColor.None);
        return appearance switch {
            DecalAppearance => DecalDefault(metadata, EquipColor.None, random),
            CapAppearance => CapDefault(metadata, EquipColor.None, random),
            _ => appearance,
        };
    }

    // A new cap (CCapExtraData::vfunc_4 @0x14059b580, commonfiles/itemextradata.cpp:735-761; its ctor @0x14059b350 sets
    // every float to 0): of the model's first slot and its first asset, a random <custom> gives the first two vectors
    // (its position and rotation), a random <userrotation> point the fourth, and a random value of the slot's first
    // <scale> the last float (ModelFloatList::GetRandomValue @0x140544c20: 1 when the list has none), the weight the
    // cap's "Editable Mesh" morph is drawn at (equipment.cpp:2829-2834). The third vector stays 0. The floats are
    // written in that order (vfunc_5). An item without its model's slot gets them all at 0, as the client without one.
    public static CapAppearance CapDefault(ItemMetadata metadata, EquipColor color, Random random) {
        if (metadata.Cap is not { } cap) {
            return new CapAppearance(color);
        }
        Vector3 position = default, rotation = default, point = default;
        if (cap.Customs.Length > 0) {
            CapCustomMetadata custom = cap.Customs[random.Next(cap.Customs.Length)];
            (position, rotation) = (custom.Position, custom.Rotation);
        }
        if (cap.Points.Length > 0) {
            point = cap.Points[random.Next(cap.Points.Length)];
        }
        return new CapAppearance(color, position, rotation, default, point, CapScale(cap, random));
    }

    private static float CapScale(ItemMetadataCap cap, Random random) =>
        cap.Scales.Length > 0 ? cap.Scales[random.Next(cap.Scales.Length)] : 1f;

    // A new makeup decal (CDecalExtraData::vfunc_4 @0x14059a480, commonfiles/itemextradata.cpp:471-494): x, y and angle 0
    // and scale 1 (the decal block's defaults, CharacterDecalData::CharacterDecalData @0x1401e4000), then a random <custom>
    // of the decal gives x, y and angle (its rotation's z), and a random value of the first slot's first <scale> the scale
    // (ModelFloatList::GetRandomValue @0x140544c20: 1 when the list has none). The four floats are written x, y, scale,
    // angle (vfunc_5 @0x14059a6b0). An item without an FD slot gets them all at 0, as the client without a decal block.
    public static DecalAppearance DecalDefault(ItemMetadata metadata, EquipColor color, Random random) {
        if (metadata.Decal is not { } decal) {
            return new DecalAppearance(color);
        }
        float x = 0f, y = 0f, angle = 0f;
        if (decal.Customs.Length > 0) {
            DecalCustomMetadata custom = decal.Customs[random.Next(decal.Customs.Length)];
            (x, y, angle) = (custom.X, custom.Y, custom.Angle);
        }
        float scale = decal.Scales.Length > 0 ? decal.Scales[random.Next(decal.Scales.Length)] : 1f;
        return new DecalAppearance(color, x, y, scale, angle);
    }

    // The appearance a stored item is loaded with. A row whose appearance is not its item's class (a cap stored with
    // the plain color appearance, as a row written outside the server can be) would be written short or long, and the
    // client, reading the cap's floats, misreads the rest of the bag list: every item of that tab is lost. Such a row
    // loads with its item's class and its color, its floats as the rules below give a row of that class with them all
    // at 0; its next save stores it. A makeup row with all
    // four floats at 0 was made by the server before it gave a new decal its model's values (the beauty shop sends the
    // values the player set, never all 0): the client draws no decal of scale 0 (equipment.cpp:1745), so the row loads
    // with a new decal's values and its color; a cap row whose last float is 0 is loaded by LoadedCap.
    public static ItemAppearance LoadedAppearance(ItemAppearance stored, ItemMetadata metadata) {
        ItemAppearance wanted = NewAppearance(metadata, stored.Color);
        if (wanted.GetType() != stored.GetType()) {
            return LoadedAppearance(wanted, metadata);
        }
        return stored switch {
            DecalAppearance { Position1: 0f, Position2: 0f, Position3: 0f, Position4: 0f } =>
                DecalDefault(metadata, stored.Color, Random.Shared),
            CapAppearance { Unknown: 0f } storedCap when metadata.Cap is { } cap && !cap.Scales.Contains(0f) =>
                LoadedCap(storedCap, metadata, Random.Shared),
            _ => stored,
        };
    }

    // A cap row whose last float is 0 that its model can not give was made by the server before it gave a new cap its
    // model's values (the client only sends back the values it has, CCapExtraData::vfunc_5, with the ones the player
    // moved). With all four vectors also at 0 it loads as a new cap with its color; else it keeps the vectors the
    // player set and takes a new cap's last float.
    private static CapAppearance LoadedCap(CapAppearance stored, ItemMetadata metadata, Random random) {
        if (stored.Position1 == Vector3.Zero && stored.Position2 == Vector3.Zero && stored.Position3 == Vector3.Zero
            && stored.Position4 == Vector3.Zero) {
            return CapDefault(metadata, stored.Color, random);
        }
        return new CapAppearance(stored.Color, stored.Position1, stored.Position2, stored.Position3, stored.Position4,
            CapScale(metadata.Cap!, random));
    }

    // The transfer flag a stored item is loaded with: a row whose rarity LoadedRarity raised takes its rule's flag at
    // that rarity when its flag is still the one its rule gave at the stored rarity (nothing changed it since), as a
    // copy made now has it; so it stacks with those copies. Its trades left and binding stay.
    public static TransferFlag LoadedTransferFlag(TransferFlag stored, int storedRarity, int rarity, ItemMetadata metadata) =>
        rarity != storedRarity && stored == TransferFlagOf(metadata, storedRarity) ? TransferFlagOf(metadata, rarity) : stored;

    public void WriteTo(IByteWriter writer) {
        writer.WriteInt(Amount);
        if (ClientVersion.IsGms2) {
            writer.WriteInt(); // a title item's titles collected
        }
        writer.WriteInt(-1);
        writer.WriteLong(CreationTime);
        writer.WriteLong(ExpiryTime);
        writer.WriteLong();
        writer.WriteInt(TimeChangedOption);
        writer.WriteInt(RemainUses);
        writer.WriteBool(IsLocked);
        writer.WriteLong(UnlockTime);
        writer.WriteShort(GlamorForges);
        writer.WriteBool(false);
        writer.WriteInt(GachaDismantleId);

        // The client reads the extra floats by the model's first slot (FD decal, HR hair) or type 1 subtype 13 (cap;
        // CItemData::CreateExtraData, itemdata.cpp:1430-1451); the ctor picks the class by SlotNames[0] (HR, FD, CP),
        // which gives the same class for every KR item the client has. The Default (color only) is for an item
        // without one; none is made: the ctor, Clone, Mutate and the DB row always carry an appearance.
        writer.WriteClass<ItemAppearance>(Appearance ?? ItemAppearance.Default);
        if (ClientVersion.IsGms2) {
            (Stats ?? ItemStats.Default).WriteGms2(writer, gem: Metadata.Property.Type is 13);
        } else {
            writer.WriteClass<ItemStats>(Stats ?? ItemStats.Default);
        }
        writer.WriteClass<ItemEnchant>(Enchant ?? ItemEnchant.Default);
        writer.WriteClass<ItemLimitBreak>(LimitBreak ?? ItemLimitBreak.Default);

        // The client reads these blocks with independent ifs (ugc, gem, custom music, pet; CItem::ReadFromStream,
        // commonfiles/item.cpp:2671-2698). At most one applies to any item in the KR and NA data: ugc meshes are on
        // types 1, 6 and 9 only (type 22 has none), badges are type 7, pets 11 and custom scores 12, so the else-if
        // chain writes the same bytes.
        if (Template != null && Blueprint != null) {
            writer.WriteClass<UgcItemLook>(Template);
            writer.WriteClass<ItemBlueprint>(Blueprint);
        } else if (Pet != null) {
            writer.WriteClass<ItemPet>(Pet);
        } else if (Music != null) {
            writer.WriteClass<ItemCustomMusicScore>(Music);
        } else if (Badge != null) {
            // The gem block carries the badge's gem data id, which is not always the item id (ItemMetadataProperty.GemId).
            Badge.WriteTo(writer, Metadata.Property.GemId is > 0 ? Metadata.Property.GemId.Value : Badge.Id);
        }

        writer.WriteClass<ItemTransfer>(Transfer ?? ItemTransfer.Default);
        writer.WriteClass<ItemSocket>(Socket ?? ItemSocket.Default);
        writer.WriteClass<ItemCoupleInfo>(CoupleInfo ?? ItemCoupleInfo.Default);
        // The character that put a moveDisable item into the storage (CItem's last block, commonfiles/item.cpp
        // FUN_14052a480/FUN_14052a4f0); empty for every other item.
        writer.WriteClass<ItemBinding>(Binding ?? ItemBinding.Default);
    }

    public void ReadFrom(IByteReader reader) {
        Amount = reader.ReadInt();
        reader.ReadInt();
        CreationTime = reader.ReadLong();
        ExpiryTime = reader.ReadLong();
        reader.ReadLong();
        TimeChangedOption = reader.ReadInt();
        RemainUses = reader.ReadInt();
        IsLocked = reader.ReadBool();
        UnlockTime = reader.ReadLong();
        GlamorForges = reader.ReadShort();
        reader.ReadBool();
        reader.ReadInt();

        Appearance = reader.ReadClass<ItemAppearance>();
        Stats = reader.ReadClass<ItemStats>();
        Enchant = reader.ReadClass<ItemEnchant>();
        LimitBreak = reader.ReadClass<ItemLimitBreak>();

        if (Template != null && Blueprint != null) {
            Template = reader.ReadClass<UgcItemLook>();
            Blueprint = reader.ReadClass<ItemBlueprint>();
        } else if (Pet != null) {
            Pet = reader.ReadClass<ItemPet>();
        } else if (Music != null) {
            Music = reader.ReadClass<ItemCustomMusicScore>();
        } else if (Badge != null) {
            Badge = reader.ReadClass<ItemBadge>();
        }

        Transfer = reader.ReadClass<ItemTransfer>();
        Socket = reader.ReadClass<ItemSocket>();
        CoupleInfo = reader.ReadClass<ItemCoupleInfo>();
        Binding = reader.ReadClass<ItemBinding>();
    }
}
