using System.Diagnostics.CodeAnalysis;
using System.Security;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.Util.Sync;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.PacketHandlers;

public class MeretMarketHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.MeretMarket;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required TableMetadataStorage TableMetadata { private get; init; }
    public required ServerTableMetadataStorage ServerTableMetadata { private get; init; }
    public required BanWordStorage BanWordStorage { private get; init; }
    private ConstantsTable Constants => ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    internal Func<DateTime> Clock { get; set; } = () => DateTime.Now;
    internal Func<int, int>? RandomPicker { get; set; }

    private Func<int, RandomSalePick?> RandomPickLookup(GameSession session) {
        DateTime now = Clock();
        return productId => CashTestCatalog.GetRandomSalePick(session.AccountId, productId, now);
    }

    // The buy counts sent with a product; the stored ones are read once, and only for a page with a limited product.
    private Func<PremiumMarketItem, MeretMarketCounts> CountLookup(GameSession session) {
        DateTimeOffset now = Clock();
        IReadOnlyList<MeretMarketBuys>? stored = null;
        return item => {
            if (!MeretMarketLimits.IsLimited(item.Metadata)) {
                return default;
            }
            if (stored == null) {
                using GameStorage.Request db = session.GameStorage.Context();
                stored = db.GetMeretMarketBuys(session.AccountId, session.CharacterId);
            }
            return MeretMarketLimits.Counts(item.Metadata, stored, now);
        };
    }

    private enum Command : byte {
        LoadPersonalListings = 11,
        LoadSales = 12,
        ListItem = 13,
        RemoveListing = 14,
        UnlistItem = 15,
        RelistItem = 18,
        FreeRelist = 19,
        CollectProfit = 20,
        LoadDesigners = 22,
        AddDesigner = 23,
        RemoveDesigner = 24,
        LoadDesignerItems = 25,
        OpenShop = 27,
        BlueprintClear = 28,
        FindItem = 29,
        Purchase = 30,
        LoadPremiumById = 32,
        LoadUgcById = 33,
        Featured = 101,
        OpenUgcShop = 102,
        AdProducts = 103, // sent when the market dialog opens; answered with 103 (OnAdProducts)
        Search = 104,
        BlueprintSearch = 105,
        SaleSettings = 107, // sent when the market dialog opens; answered with 107 (OnSettleSettings)
        RandomSaleRequest = 111,
        RandomSalePay = 112,
        RandomSaleCreate = 114,
        RandomSaleRequestNotice = 115,
        RandomSalePayNotice = 116,
        RandomSaleRequestOther = 118,
        RequestSaleMarket = 201,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        // A listing (a design sells from it), a relist, the profit collect and a purchase move items or currency:
        // refused in a design lab room with the "cannot use here" notice. The ones a dialog waits on also get their
        // error answer (HandleListItem, HandleRelistItem, HandleFreeRelist, HandlePurchase; the collect its failed
        // collect, which ends the collect button's wait as UgcMarketManager's does). Browsing goes on.
        if (command == Command.CollectProfit && DesignLabRules.RefusesTransfer(session)) {
            session.Send(MeretMarketPacket.Error(MeretMarketError.CollectKind, MeretMarketError.CollectFailed));
            return;
        }
        switch (command) {
            case Command.LoadPersonalListings:
                HandleLoadPersonalListings(session);
                return;
            case Command.LoadSales:
                HandleLoadSales(session);
                return;
            case Command.ListItem:
                HandleListItem(session, packet);
                return;
            case Command.RelistItem:
                HandleRelistItem(session, packet);
                return;
            case Command.CollectProfit:
                HandleCollectProfit(session, packet);
                return;
            case Command.LoadDesigners:
                HandleLoadDesigners(session, packet);
                return;
            case Command.AddDesigner:
                HandleAddDesigner(session, packet);
                return;
            case Command.RemoveDesigner:
                HandleRemoveDesigner(session, packet);
                return;
            case Command.LoadDesignerItems:
                HandleLoadDesignerItems(session, packet);
                return;
            case Command.RemoveListing:
                HandleRemoveListing(session, packet);
                return;
            case Command.UnlistItem:
                HandleUnlistItem(session, packet);
                return;
            case Command.OpenShop:
                HandleOpenShop(session, packet);
                return;
            case Command.Purchase:
                HandlePurchase(session, packet);
                return;
            case Command.Featured:
                HandleFeatured(session, packet);
                return;
            case Command.OpenUgcShop:
                HandleOpenUgcShop(session);
                return;
            case Command.AdProducts:
                session.Send(MeretMarketPacket.AdProducts());
                return;
            case Command.SaleSettings:
                session.Send(MeretMarketPacket.SaleSettings(Constant.UGCShopProfitDelayDays));
                return;
            case Command.FindItem:
                HandleFindItem(session, packet);
                return;
            case Command.Search:
                HandleSearch(session, packet);
                return;
            case Command.BlueprintClear:
            case Command.BlueprintSearch:
                HandleBlueprintSearch(session, packet);
                return;
            case Command.FreeRelist:
                HandleFreeRelist(session, packet);
                return;
            case Command.LoadPremiumById:
                HandleLoadPremiumById(session, packet);
                return;
            case Command.LoadUgcById:
                HandleLoadUgcById(session, packet);
                return;
            case Command.RandomSaleRequest:
            case Command.RandomSalePay:
                HandleRandomSaleBuy(session, packet, command);
                return;
            case Command.RandomSaleCreate:
                HandleRandomSaleCreate(session, packet);
                return;
            case Command.RandomSaleRequestNotice:
            case Command.RandomSalePayNotice:
                HandleRandomSaleNotice(session, packet, command);
                return;
            case Command.RandomSaleRequestOther:
                HandleRandomSaleRequestOther(session, packet);
                return;
            case Command.RequestSaleMarket:
                HandleRequestSaleMarket(session);
                return;
        }
    }

    private void HandleLoadPersonalListings(GameSession session) {
        session.UgcMarket.Load();
    }

    private void HandleLoadSales(GameSession session) {
        session.UgcMarket.RefreshSales();
    }

    private void HandleListItem(GameSession session, IByteReader packet) {
        long itemUid = packet.ReadLong();
        long price = packet.ReadLong();
        bool promote = packet.ReadBool();
        string tagText = packet.ReadUnicodeString();
        string[] tags = tagText.Split(",");
        string description = packet.ReadUnicodeString();
        long shownFee = packet.ReadLong(); // the fee the dialog showed: the server charges its own, never more than this

        // A refusal answers MeretMarket 0x00 with the client's own code, in the order the register dialog checks
        // before it sends (uimeratmarketregisterdialog.cpp:966): already listed, not a design it may list, 100
        // listings, then the fee.
        void Refuse(int error) => session.Send(MeretMarketPacket.Error((byte) Command.ListItem, error, ugcId: itemUid));

        if (DesignLabRules.RefusesTransfer(session)) {
            Refuse(MeretMarketError.Common);
            return;
        }

        Item? item = GetUgcItem(itemUid);
        // A survival match item may not be listed (SurvivalItemRules); the dialog gets the "cannot register this item"
        // message. Chosen here.
        if (item != null && SurvivalItemRules.IsMatchOnly(item.Metadata)) {
            Refuse(MeretMarketError.DisableUgcItem);
            return;
        }
        // The item and every gem in its sockets may go to the market (FUN_140633d50, which the dialog checks for designs
        // and scores alike).
        if (item != null && !MarketRegistrable(session, item)) {
            Refuse(MeretMarketError.DisableUgcItem);
            return;
        }

        // A composed score is listed by its item uid (UGCMarketMusicScore), a design by its look.
        bool score = item?.Music != null && item.Type.IsMusicScore;
        if (score) {
            if (!ScoreListable(session, item!)) {
                Refuse(MeretMarketError.DisableUgcItem);
                return;
            }
            if (session.UgcMarket.IsScoreListed(item!.Uid)) {
                Refuse(MeretMarketError.AlreadyListed);
                return;
            }
        } else {
            if (item?.Template == null || item.Template.Id == 0) {
                Refuse(MeretMarketError.DisableUgcItem);
                return;
            }

            if (session.UgcMarket.IsDesignListed(item.Template.Id)) {
                Refuse(MeretMarketError.AlreadyListed);
                return;
            }

            // The dialog only offers a design the player made (CItem 0x140526060 on the look's owner ids).
            if (item.Template.AccountId != session.AccountId) {
                Refuse(MeretMarketError.DisableUgcItem);
                return;
            }
        }

        if (session.UgcMarket.ListingCount >= MaxListings) {
            Refuse(MeretMarketError.RegisterLimit);
            return;
        }

        if (!TableMetadata.MeretMarketCategoryTable.Entries.TryGetValue((int) MeretMarketSection.Ugc, out IReadOnlyDictionary<int, MeretMarketCategoryTable.Tab>? tab)) {
            Refuse(MeretMarketError.InvalidCategory);
            return;
        }

        if (!UgcMarketRules.InRange(SellPriceRange(item.Metadata.Id), price)) {
            Refuse(MeretMarketError.RegisterPrice);
            return;
        }

        if (!TextsAllowed(tagText, description)) {
            Refuse(MeretMarketError.BanWord);
            return;
        }

        int tabId = tab.FirstOrDefault(kv => kv.Value.Categories.Contains(item.Metadata.Property.Category)).Key;

        // The fee is held (taken, not yet shown) and stored with the listing's row in one transaction (TrySavePurchase).
        // Before, the row was stored first and the wallet after it, so a crash in between kept the listing and gave the
        // fee back.
        long listingFee = UgcMarketRules.RegisterFee(session.UgcMarket.ActiveListingCount(), score, promote, Constants.UGCShopAdFeeMerat, Target.LOCALE == "CN", ClientVersion.IsGms2);
        if (listingFee > shownFee) {
            // The seller's listings on sale changed since the dialog was drawn. No answer of the client names a changed
            // fee, so it is the general one.
            Refuse(MeretMarketError.Common);
            return;
        }
        if (Pay(session, listingFee, MeretMarketCurrencyType.Meret, notify: false) != StringCode.s_empty_string) {
            Refuse(MeretMarketError.LackMerat);
            return;
        }

        var marketItem = new UgcMarketItem(item.Metadata) {
            SellerAccountId = session.AccountId,
            SellerCharacterId = session.CharacterId,
            SellerCharacterName = session.PlayerName,
            Description = description,
            Tags = tags,
            Look = item.Template ?? new UgcItemLook(),
            Blueprint = item.Blueprint ?? new ItemBlueprint(),
            MusicScore = score ? UgcItemMusicScore.From(item.Uid, item.Music!) : new UgcItemMusicScore(),
            Status = UgcMarketListingStatus.Active,
            PromotionEndTime = promote ? DateTime.Now.AddHours(Constants.UGCShopAdHour).ToEpochSeconds() : 0,
            ListingEndTime = DateTime.Now.AddDays(Constants.UGCShopSaleDay).ToEpochSeconds(),
            CreationTime = DateTime.Now.ToEpochSeconds(),
            Price = price,
            TabId = tabId,
        };

        UgcMarketItem? listed = null;
        // Nothing listed: the fee goes back before the account lock is given back.
        if (!session.TrySavePurchase(db => (listed = db.CreateUgcMarketItem(marketItem)) != null, undo: () =>
                Settle(session, listingFee, MeretMarketCurrencyType.Meret, stored: false, mesoSends: 0)) || listed == null) {
            Logger.Error("Failed to create UGC market item: {ItemUid}", itemUid);
            Refuse(MeretMarketError.Common);
            return;
        }
        Settle(session, listingFee, MeretMarketCurrencyType.Meret, stored: true, mesoSends: 0);

        session.UgcMarket.ListItem(listed);
        return;

        Item? GetUgcItem(long uid) {
            Item? result = session.Item.Inventory.Get(uid);
            if (result != null) {
                return result;
            }

            result = session.Item.GetOutfit(uid) ?? session.Item.Furnishing.GetCube(uid);
            if (result != null) {
                return result;
            }

            // The register dialog also offers a design placed on one of the player's plots, by the cube's uid (the
            // cube stock, CollectListableItems/CanFindItem, uimeratmarketregisterdialog.cpp:527, 614). The listing
            // needs only the cube's item and design; nothing is taken from the plot.
            PlotCube? cube = session.Item.Furnishing.GetPlacedCube(uid);
            return cube?.Template == null ? null : new Item(cube.Metadata) { Template = cube.Template.Clone() };
        }
    }

    // The score the register dialog offers (FUN_1406a5a50, meratmarketbasketinfo.cpp:2620), with UGCMarketMusicScore
    // on: a composed score, not locked (a bought copy is), written by this account, with no play used and of rarity 2.
    internal static bool ScoreListable(GameSession session, Item item) {
        if (!session.ServerTableMetadata.FeatureTable.IsOn(MusicScoreFeature) || item.Music == null) {
            return false;
        }
        return !item.Music.IsLocked && item.Music.AuthorId == session.AccountId
            && item.RemainUses == (item.Metadata.Music?.PlayCount ?? -1) && item.Rarity == ScoreRarity;
    }

    private const int ScoreRarity = 2;

    // FUN_140633d50 (itemsocketsystemutil.cpp:2407): the item's transfer allows the market (CItemTransfer::
    // CanRegisterMeratMarket: the item data's enableRegisterMeratMarket; its enchant part is always false) and so does
    // every gem in an open socket (CItemSocket::CheckGemsMeratMarketRegistrable, itemsocket.cpp:835: each gem's own
    // enableRegisterMeratMarket; a gem with no data passes).
    internal static bool MarketRegistrable(GameSession session, Item item) {
        if (!item.Metadata.Limit.EnableMeretMarket) {
            return false;
        }
        foreach (ItemGemstone? gem in item.Socket?.Sockets ?? []) {
            if (gem == null || gem.ItemId == 0 || !session.ItemMetadata.TryGet(gem.ItemId, out ItemMetadata? gemMetadata)) {
                continue;
            }
            if (!gemMetadata.Limit.EnableMeretMarket) {
                return false;
            }
        }
        return true;
    }

    internal const string MusicScoreFeature = "UGCMarketMusicScore";

    // The register and resale dialogs' ValidateTexts (uimeratmarketregisterdialog.cpp:870): the tag line and the
    // description pass the ban word check (CBanTextChecker::CheckMarketProductName, CheckMarketDescription) and the
    // description is at most 200 characters.
    internal const int MaxDescription = 200;
    // The tag line comes from the dialog's three tag inputs (m_inputTag1..3), each capped at the UgcTagLengthMax
    // constant (SetTagInputMaxChars(GetTagInputLimit()), uimeratmarketregisterdialog.cpp:332, 478, 1100; KR 6), and
    // joined with ", " (the movie's split word). An input may itself hold commas, so the line is not split here.
    internal const int MaxTags = 3;
    internal const string TagSeparator = ", ";

    private bool TextsAllowed(string tagText, string description) {
        return description.Length <= MaxDescription && TagsAllowed(tagText, Constants.UgcTagLengthMax)
            && !BanWordStorage.ContainsBannedWord(tagText, BanTextChecks.Market) && !BanWordStorage.ContainsBannedWord(description, BanTextChecks.Market);
    }

    // Before, the tag line had no length at all: a changed client stored and showed any length. The line is held to
    // what the dialog can send, three full inputs and two separators; a constant of 0 (not ingested) leaves it unchecked.
    internal static bool TagsAllowed(string tagText, int maxTagLength) {
        return maxTagLength <= 0 || tagText.Length <= MaxTags * maxTagLength + (MaxTags - 1) * TagSeparator.Length;
    }

    private void HandleRelistItem(GameSession session, IByteReader packet) {
        long ugcMarketItemId = packet.ReadLong();
        long price = packet.ReadLong();
        bool promote = packet.ReadBool();
        string tagText = packet.ReadUnicodeString();
        string[] tags = tagText.Split(",");
        string description = packet.ReadUnicodeString();
        long shownFee = packet.ReadLong(); // the fee the dialog showed: the server charges its own, never more than this

        void Refuse(int error) => session.Send(MeretMarketPacket.Error((byte) Command.RelistItem, error, ugcId: ugcMarketItemId));

        if (DesignLabRules.RefusesTransfer(session)) {
            Refuse(MeretMarketError.Common);
            return;
        }

        if (!session.UgcMarket.TryGetItem(ugcMarketItemId, out UgcMarketItem? item)) {
            Refuse(MeretMarketError.NotSale);
            return;
        }
        // The resale form is only offered for a listing whose time ran out (OnClickRemoveSale, state 3).
        if (item.ListingEndTime > DateTime.Now.ToEpochSeconds()) {
            Refuse(MeretMarketError.AlreadySale);
            return;
        }
        if (!UgcMarketRules.InRange(SellPriceRange(item.ItemMetadata.Id), price)) {
            Refuse(MeretMarketError.RegisterPrice);
            return;
        }

        if (!TextsAllowed(tagText, description)) {
            Refuse(MeretMarketError.BanWord);
            return;
        }

        bool score = new ItemType(item.ItemMetadata.Id).IsMusicScore;
        // Held and stored with the listing's row, as for a new listing.
        long listingFee = UgcMarketRules.RegisterFee(session.UgcMarket.ActiveListingCount(), score, promote, Constants.UGCShopAdFeeMerat, Target.LOCALE == "CN", ClientVersion.IsGms2);
        if (listingFee > shownFee) {
            // The seller's listings on sale changed since the dialog was drawn. No answer of the client names a changed
            // fee, so it is the general one.
            Refuse(MeretMarketError.Common);
            return;
        }
        if (Pay(session, listingFee, MeretMarketCurrencyType.Meret, notify: false) != StringCode.s_empty_string) {
            Refuse(MeretMarketError.LackMerat);
            return;
        }

        (long Price, long PromotionEndTime, long ListingEndTime, UgcMarketListingStatus Status, byte RelistKind, bool FreeRelistUsed, string Description, string[] Tags) before =
            (item.Price, item.PromotionEndTime, item.ListingEndTime, item.Status, item.RelistKind, item.FreeRelistUsed, item.Description, item.Tags);
        item.Price = price;
        item.PromotionEndTime = promote ? DateTime.Now.AddHours(Constants.UGCShopAdHour).ToEpochSeconds() : 0;
        item.ListingEndTime = DateTime.Now.AddDays(Constants.UGCShopSaleDay).ToEpochSeconds();
        item.Status = UgcMarketListingStatus.Active;
        item.RelistKind = 0;
        // The free relist is the first relist (s_meratmarket_free_resale_confirm); once relisted for the fee, a later
        // expiry offers the paid relist only. Chosen here: the client does not show either way.
        item.FreeRelistUsed = true;
        item.Description = description;
        item.Tags = tags;

        // Not stored: the listing is put back as it was and the fee goes back, before the account lock is given back.
        if (!session.TrySavePurchase(db => db.SaveUgcMarketItem(item), undo: () => {
                (item.Price, item.PromotionEndTime, item.ListingEndTime, item.Status, item.RelistKind, item.FreeRelistUsed, item.Description, item.Tags) = before;
                Settle(session, listingFee, MeretMarketCurrencyType.Meret, stored: false, mesoSends: 0);
            })) {
            Refuse(MeretMarketError.Common);
            return;
        }
        Settle(session, listingFee, MeretMarketCurrencyType.Meret, stored: true, mesoSends: 0);

        session.Send(MeretMarketPacket.RelistItem(item));
    }

    // The client's own listing cap (FUN_140ebc4a0, the 0x79 message).
    private const int MaxListings = 100;

    // The register dialog's price range for an item (GetSellPriceRange).
    private (long Min, long Max) SellPriceRange(int itemId) {
        TableMetadata.UgcDesignTable.Entries.TryGetValue(itemId, out UgcDesignTable.Entry? design);
        return UgcMarketRules.PriceRange(Constants.UGCShopSellMinPrice, Constants.UGCShopSellMaxPrice,
            design?.MarketMinPrice ?? 0, design?.MarketMaxPrice ?? 0, new ItemType(itemId).IsMusicScore, Target.LOCALE == "CN", ClientVersion.IsGms2);
    }

    private void HandleCollectProfit(GameSession session, IByteReader packet) {
        long saleId = packet.ReadLong();
        session.UgcMarket.CollectProfit(saleId);
    }

    private void HandleLoadDesigners(GameSession session, IByteReader packet) {
        session.UgcMarket.LoadDesigners();
    }

    private void HandleAddDesigner(GameSession session, IByteReader packet) {
        long characterId = packet.ReadLong();
        session.UgcMarket.AddDesigner(characterId);
    }

    private void HandleRemoveDesigner(GameSession session, IByteReader packet) {
        long characterId = packet.ReadLong();
        session.UgcMarket.RemoveDesigner(characterId);
    }

    private void HandleLoadDesignerItems(GameSession session, IByteReader packet) {
        long characterId = packet.ReadLong();
        session.UgcMarket.LoadDesignerItems(characterId);
    }

    private void HandleRemoveListing(GameSession session, IByteReader packet) {
        packet.ReadInt(); // 0
        long ugcMarketItemId = packet.ReadLong();
        packet.ReadLong(); // duplicate id read?

        session.UgcMarket.RemoveListing(ugcMarketItemId);
    }

    private void HandleUnlistItem(GameSession session, IByteReader packet) {
        packet.ReadInt(); // 0
        long ugcMarketItemId = packet.ReadLong();
        packet.ReadLong(); // duplicate id read?

        session.UgcMarket.UnlistItem(ugcMarketItemId);
    }

    private void HandleOpenShop(GameSession session, IByteReader packet) {
        MeretMarketSearch meretMarketSearch = packet.ReadClass<MeretMarketSearch>();

        (ICollection<MarketItem> entries, int totalItems) = AnswerSearch(session, meretMarketSearch, MeretMarketSection.All);

        session.Send(MeretMarketPacket.LoadItems(entries, totalItems, meretMarketSearch.Page, RandomPickLookup(session), CountLookup(session)));
    }

    private void HandlePurchase(GameSession session, IByteReader packet) {
        byte kind = packet.ReadByte();
        int premiumMarketId = packet.ReadInt();
        long ugcItemId = packet.ReadLong();
        int flag = packet.ReadInt();
        int childMarketItemId = packet.ReadInt();
        long unk1 = packet.ReadLong();
        int itemIndex = packet.ReadInt();
        int totalQuantity = packet.ReadInt();
        int unk2 = packet.ReadInt();
        bool gift = packet.ReadBool();
        string playerName = packet.ReadUnicodeString();
        string message = packet.ReadUnicodeString();
        // The price of the page or bill: one unit of the picked option (CMeratMarketMan::FUN_140d60a80, meratmarketman.cpp:1834;
        // the bill's, :3037). The server charges its own price; a buy that shows another one is refused (0x95).
        long price = packet.ReadLong();
        // BuyPacket::Write ends with a flag and the pay type the bill dialog chose (its choice 0 meso, 1 meret,
        // 2 red meret, 3 the product's own currency, sent as 1, 3, 9 and 0x11), then four ints the server does not use.
        byte payType = 0;
        if (packet.Available >= 2) {
            packet.ReadBool();
            payType = packet.ReadByte();
        }

        // Without its 0x1F answer the client's purchase queue waits for good (Fail).
        if (DesignLabRules.RefusesTransfer(session)) {
            Fail(PurchaseErrorUnknown);
            return;
        }
        if (gift) {
            int giftError = Gift(session, premiumMarketId, childMarketItemId, ugcItemId, playerName, message, payType, price);
            if (giftError != 0) {
                Fail(giftError);
                return;
            }
            session.Send(MeretMarketPacket.Purchase(kind, flag, childMarketItemId, unk1, totalQuantity, itemIndex, unk2, price, premiumMarketId, ugcItemId,
                true, playerName, message, payType));
            return;
        }

        int error = PurchaseErrorUnknown;
        PaybackRecord? paybackBefore = session.Player.Value.Account.Payback;
        PreparedBuy? buy = ugcItemId > 0 ? PrepareUgcBuy(session, ugcItemId, price, out error)
            : PreparePremiumBuy(session, premiumMarketId, childMarketItemId, price, out error);
        if (buy == null) {
            Fail(error);
            return;
        }

        // The price is held (taken, not yet shown) and the wallet, the sale's row, the payback month a payback buy
        // counts in and the item (a bag row, or a mail when the bag does not take it) are stored in one transaction
        // (TrySavePurchase). Any stock is reserved before taking currency; on a store failure or refusal, payback,
        // currency and stock are restored inside undo before the account lock is released.
        if (buy.ReserveStock != null && !buy.ReserveStock()) {
            Fail(PurchaseErrorSoldOut);
            return;
        }
        long mesoSends = session.Currency.MesoSends;
        StringCode payResult = Pay(session, buy.Price, buy.Currency, notify: false);
        if (payResult != StringCode.s_empty_string) {
            buy.ReleaseStock?.Invoke();
            Fail(PayError(session, payResult));
            return;
        }
        if (buy.Payback) {
            PaybackService.Spend(session, buy.Price, Clock());
        }
        bool paybackCounted = !Equals(paybackBefore, session.Player.Value.Account.Payback);
        var bagRows = new List<Item>();
        var mailed = new List<Mail>();
        MeretMarketTake? full = null;
        bool stored = session.TrySavePurchase(db => {
            // The counts of a limited product, again: another buy may have taken the last one since they were read.
            if (buy.Takes.Count > 0 && !db.TakeMeretMarketBuys(buy.Takes, buy.CheckedAt, out full)) {
                return false;
            }
            if (!buy.RecordSale(db) || (paybackCounted && !db.SavePayback(session.Player))) {
                return false;
            }
            // All of it (pieces of SlotMax; a currency or medal item needs no slot), as Add takes all or none. A set goes
            // to the bag whole or by mail whole, one mail per item.
            bool toBag = session.Item.Inventory.TakesAll(buy.Items);
            foreach (Item item in buy.Items) {
                if (toBag) {
                    if (db.CreateItem(session.CharacterId, item) is not { } row) {
                        return false;
                    }
                    bagRows.Add(row);
                } else {
                    if (WriteBoughtMail(db, session.CharacterId, item) is not { } mail) {
                        return false;
                    }
                    mailed.Add(mail);
                }
            }
            return true;
        }, refused: () => full != null, undo: () => {
            session.Player.Value.Account.Payback = paybackBefore;
            Settle(session, buy.Price, buy.Currency, stored: false, mesoSends);
            buy.ReleaseStock?.Invoke();
        }, out _);
        if (full is { } reached) {
            Fail(LimitError(reached));
            return;
        }
        if (!stored) {
            Logger.Error("Meret market buy of {Product} not stored, nothing given or charged CharacterId={CharacterId}",
                ugcItemId > 0 ? ugcItemId : premiumMarketId, session.CharacterId);
            Fail(PurchaseErrorUnknown);
            return;
        }
        Settle(session, buy.Price, buy.Currency, stored: true, mesoSends);
        // The room was checked in the transaction; a bag filled meanwhile (on the field's thread) gets the stored row
        // by mail. Logged either way; a row neither added nor mailed is still the character's, so a relog has it.
        foreach (Item bagRow in bagRows) {
            if (session.Item.Inventory.Add(bagRow, true)) {
                continue;
            }
            bool mailedNow = session.Item.MailHeldItem(bagRow);
            Logger.Error("Meret market item {ItemId} x{Amount} (paid {Price} {Currency}) not added to the bag of {CharacterId}: {Outcome}",
                bagRow.Id, bagRow.Amount, buy.Price, buy.Currency, session.CharacterId, mailedNow ? "mailed" : "not mailed, the row stays the character's");
        }
        foreach (Mail mail in mailed) {
            session.World.NotifyMail(session.CharacterId, mail.Id);
        }
        if (paybackCounted && PaybackService.Shown(session, DateTime.Now)) {
            PaybackService.SendStatus(session, DateTime.Now);
        }
        // limited_bundle_buy's code is the product bought (the KR package trophies 92000104-92000151 name products
        // 3000147-3000194); a design is not a product, so only a premium buy counts.
        if (ugcItemId <= 0) {
            session.ConditionUpdate(ConditionType.limited_bundle_buy, codeLong: childMarketItemId != 0 ? childMarketItemId : premiumMarketId);
        }

        session.Send(MeretMarketPacket.Purchase(kind, flag, childMarketItemId, unk1, totalQuantity, itemIndex, unk2, price, premiumMarketId, ugcItemId,
            false, playerName, message, payType, buy.Product != null ? CountLookup(session)(buy.Product) : default));
        return;

        // Without a 0x1F answer the client's purchase queue waits for good.
        void Fail(int code) {
            session.Send(MeretMarketPacket.FailPurchase(kind, flag, childMarketItemId, unk1, totalQuantity, itemIndex, unk2, price, premiumMarketId, ugcItemId, code,
                gift, playerName, message, payType));
        }
    }

    // Purchase error codes with their own text in CMeratMarketMan::GetPurchaseErrorText (meratmarketman.cpp).
    // A code without a case there shows the client's generic error text with the number.
    private const int PurchaseErrorUnknown = 1;
    private const int PurchaseErrorAchievementComplete = 0xB1; // s_meratmarket_error_result_buy_achieve_complete
    private const int PurchaseErrorLevel = 0xB4; // s_meratmarket_error_buy_limit_level (or the product's level text)
    private const int PurchaseErrorJob = 0xB5; // s_meratmarket_error_buy_limit_job
    public const int PurchaseErrorNotPcBang = 0xB7; // s_meratmarket_error_buy_not_pcbang
    private const int PurchaseErrorGiftCannot = 0xA4; // s_meratmarket_error_result_gift_cannot
    private const int PurchaseErrorLackMeret = 0x88; // s_meratmarket_error_result_buy_lack_merat (the box opens the charge page)
    private const int PurchaseErrorPriceType = 0x87; // s_meratmarket_error_buy_invalid_price_type
    private const int PurchaseErrorGiftOwnProduct = 0x91; // s_meratmarket_error_result_gift_own_product
    private const int PurchaseErrorGiftNoUser = 0xA6; // s_meratmarket_error_result_gift_not_exist_user
    private const int PurchaseErrorGiftSameAccount = 0xB3; // s_cashshop_err_same_account
    private const int PurchaseErrorOwnProduct = 0x90; // s_meratmarket_error_result_buy_own_product
    internal const int PurchaseErrorNotSale = 0x6A; // s_meratmarket_error_result_buy_not_sale
    internal const int PurchaseErrorPriceChanged = 0x95; // s_meratmarket_error_result_buy_change_price
    internal const int PurchaseErrorBuyLimit = 0x9D; // the player's own limit of the product is reached
    internal const int PurchaseErrorSoldOut = 0x9F; // s_meratmarket_error_result_buy_sold_out_limitedbundle
    internal const int PurchaseErrorRandomCouponNotExist = 0xA3; // s_meratmarket_error_random_coupon_not_exist
    internal const int PurchaseErrorNotSaleExpired = 0xAC; // s_meratmarket_error_not_sale_expired

    // The pay type a bill row sends for its product's currency (ASMeratMarketBuyBillData::GetPayType, FUN_14069c3e0,
    // meratmarketbasketinfo.cpp:217). A design's currency is merets.
    private static byte PayType(MeretMarketCurrencyType currency) => currency switch {
        MeretMarketCurrencyType.Meso => 1,
        MeretMarketCurrencyType.Meret => 3,
        MeretMarketCurrencyType.RedMeret => 9,
        _ => 0x11,
    };

    // A buy checked and its items (a set's are several) made, not yet paid or stored: the price in its currency, whether it counts for the
    // payback, the write of the sale's row (made in the purchase save), and optional stock reserve/release hooks.
    private sealed record PreparedBuy(
        IReadOnlyList<Item> Items,
        long Price,
        MeretMarketCurrencyType Currency,
        bool Payback,
        Func<GameStorage.Request, bool> RecordSale,
        Func<bool>? ReserveStock = null,
        Action? ReleaseStock = null) {
        // A limited product and the counts one buy of it takes.
        public PremiumMarketItem? Product { get; init; }
        public IReadOnlyList<MeretMarketTake> Takes { get; init; } = [];
        // The time the windows of Takes are from (unix seconds). The counts are stored with it too: with the store's own
        // time a buy over midnight carried the old day's count into the new day.
        public long CheckedAt { get; init; }
    }

    private static int LimitError(MeretMarketTake reached) =>
        reached.Owner == CashBuyLimitType.None ? PurchaseErrorSoldOut : PurchaseErrorBuyLimit;

    private PreparedBuy? PreparePremiumBuy(GameSession session, int premiumMarketId, int childMarketItemId, long shownPrice, out int error, bool gift = false) {
        error = PurchaseErrorUnknown;
        PremiumMarketItem? entry = session.GetPremiumMarketItem(premiumMarketId, childMarketItemId);
        // A set's contents are not sold alone: its bill sends the set's id and no content (OpenBuyBill, 0x140ebf610).
        if (entry == null || (childMarketItemId != 0 && session.GetPremiumMarketItem(premiumMarketId) is { IsSet: true })) {
            error = PurchaseErrorNotSale;
            return null;
        }

        DateTime now = Clock();
        error = SaleError(entry.Metadata.SaleStartTime, entry.Metadata.SaleEndTime, now.ToEpochSeconds());
        if (error != 0) {
            return null;
        }
        error = PurchaseErrorUnknown;

        if (entry.ProductType == 7) {
            error = PurchaseErrorNotSale;
            return null;
        }

        RandomSalePick? randomPick = null;
        if (entry.ProductType == 8) {
            randomPick = CashTestCatalog.GetRandomSalePick(session.AccountId, entry.Id, now);
            if (randomPick == null) {
                error = PurchaseErrorRandomCouponNotExist;
                return null;
            }
        }

        if ((entry.Metadata.RequireMinLevel > 0 && entry.Metadata.RequireMinLevel > session.Player.Value.Character.Level) ||
            (entry.Metadata.RequireMaxLevel > 0 && entry.Metadata.RequireMaxLevel < session.Player.Value.Character.Level)) {
            error = PurchaseErrorLevel;
            return null;
        }

        // If JobRequirement is None, no job is eligible.
        if ((entry.Metadata.JobRequirement & session.Player.Value.Character.Job.Code().FilterFlag()) == JobFilterFlag.None) {
            error = PurchaseErrorJob;
            return null;
        }

        // The product's pcCafe byte is the PC bang level it needs (CDBPremiumProduct +0x10c); the client buys it only at a
        // PC bang (FUN_140ebfe30, uimeratmarketcommon.cpp:867, from CanBuyPremiumProduct). The level is 1 at most, and a
        // PC bang's grade is at least 1, so the low level text (0xB8) is never due. No KR product sets it.
        if (entry.Metadata.PcCafe && session.PcBang.Grade <= 0) {
            error = PurchaseErrorNotPcBang;
            return null;
        }

        if (entry.Metadata.RequireAchievementId > 0 && session.Achievement.HasAchievement(entry.Metadata.RequireAchievementId, entry.Metadata.RequireAchievementRank)) {
            error = PurchaseErrorAchievementComplete;
            return null;
        }

        // The limits are the product's, for its bigger packs too. The purchase save takes the counts and compares again.
        PremiumMarketItem product = childMarketItemId == 0 ? entry : session.GetPremiumMarketItem(premiumMarketId) ?? entry;
        IReadOnlyList<MeretMarketTake> takes = MeretMarketLimits.Takes(product.Metadata, session.AccountId, session.CharacterId, now);
        if (takes.Count > 0) {
            MeretMarketCounts counts = CountLookup(session)(product);
            foreach (MeretMarketTake take in takes) {
                if ((take.Owner == CashBuyLimitType.None ? counts.Sold : counts.Bought) >= take.Limit) {
                    error = LimitError(take);
                    return null;
                }
            }
        }

        // The items are made before anything is paid: a product whose item cannot be made costs nothing.
        if (CreateItems(session, entry, now) is not { } items) {
            return null;
        }

        // Type 8 (random discount coupon): CDBPremiumProduct::GetSalePrice (meratmarketbasketinfo.cpp:685-695)
        // applies the coupon rate directly to SalePrice and bypasses CShopEventManager (PremiumMarketSale).
        long price;
        if (entry.ProductType == 8 && randomPick is { } activePick) {
            long basePrice = entry.Metadata.SalePrice > 0 ? entry.Metadata.SalePrice : entry.Price;
            int rate = Math.Clamp(activePick.Rate, 0, 100);
            price = basePrice * (100 - rate) / 100;
        } else if (entry.IsSet) {
            // A set costs its sale price, whatever event runs (GetSalePrice, type 3).
            price = entry.Metadata.SalePrice > 0 ? entry.Metadata.SalePrice : entry.Price;
        } else {
            // The client bills the sale price less the running PremiumMarketSale events (GetSalePrice); a row without a
            // sale price (a metadata db from before the ingest filled it) keeps the list price, undiscounted.
            price = entry.Metadata.SalePrice > 0
                ? EventSaleRules.PremiumMarketPrice(entry.Metadata.SalePrice, entry.Metadata.CurrencyType, entry.TabId,
                    session.FindEvent(GameEventType.PremiumMarketSale))
                : entry.Price;
        }
        if (price < 0) {
            return null;
        }
        if (price != shownPrice && WasRecentPrice(session, entry, shownPrice)) {
            price = Math.Min(price, shownPrice);
        } else if (price != shownPrice && ShowsPrice(entry, price)) {
            error = PurchaseErrorPriceChanged;
            return null;
        }
        // A gift counts for no payback month.
        bool payback = !gift && PaybackService.IsPaybackBuy(session, premiumMarketId, childMarketItemId, entry.Metadata.CurrencyType, now);
        // An earlier period is paid before this buy is: the buy is refused in the reset window and while that period
        // is still unpaid.
        if (payback && (PaybackService.BuyRefused(session, now) || !PaybackService.ReadyForBuy(session, now))) {
            error = PurchaseErrorNotSale;
            return null;
        }

        bool isTestRandomSale = Target.CashTestCatalog && entry.Id == CashTestCatalog.RandomSaleProductId;
        Func<bool>? reserveStock = isTestRandomSale ? () => CashTestCatalog.TryReserveRandomSale(1) : null;
        Action? releaseStock = isTestRandomSale ? () => CashTestCatalog.ReleaseRandomSale(1) : null;

        error = PurchaseErrorUnknown;
        return new PreparedBuy(items, price, entry.Metadata.CurrencyType, payback, db => {
            if (!db.CreateSoldMeretMarketItem(entry, session.CharacterId)) {
                Logger.Error("Failed to create Sold Meret Market Entry for {itemId}", entry.Id);
                return false;
            }
            return true;
        }, reserveStock, releaseStock) {
            Product = takes.Count > 0 ? product : null,
            Takes = takes,
            CheckedAt = now.ToEpochSeconds(),
        };
    }

    // What one buy of a premium product gives: its item, or all the contents of a set. Null when one cannot be made.
    private List<Item>? CreateItems(GameSession session, PremiumMarketItem entry, DateTime now) {
        var items = new List<Item>();
        foreach (PremiumMarketItem given in entry.IsSet ? entry.AdditionalQuantities : [entry]) {
            int amount = given.Metadata.Quantity + given.Metadata.BonusQuantity;
            Item? item = session.Field?.ItemDrop.CreateItem(given.ItemMetadata.Id, given.Metadata.Rarity, amount);
            if (item == null) {
                Logger.Error("Failed to create item {ItemId}, {Rarity}, {Quantity}", given.ItemMetadata.Id, given.Metadata.Rarity, amount);
                return null;
            }
            if (given.Metadata.DurationInDays > 0) {
                item.ExpiryTime = now.AddDays(given.Metadata.DurationInDays).ToEpochSeconds();
            }
            items.Add(item);
        }
        return items;
    }

    // A listing on sale with its design entry, and the item it sells (made, not yet paid for).
    private (UgcMarketItem Listing, Item Item)? PrepareUgcItem(GameSession session, GameStorage.Request db, long id, out int error) {
        error = PurchaseErrorNotSale;
        UgcMarketItem? ugcItem = db.GetUgcMarketItem(id);
        if (ugcItem == null) {
            return null;
        }

        error = PurchaseErrorUnknown;
        // A score has no design row: its copy has the rarity the listed score had (2, ScoreListable).
        int rarity = ScoreRarity;
        if (!ugcItem.IsMusicScore) {
            if (!TableMetadata.UgcDesignTable.Entries.TryGetValue(ugcItem.ItemMetadata.Id, out UgcDesignTable.Entry? designMetadata)) {
                return null;
            }
            rarity = designMetadata.ItemRarity;
        }

        // Only a listing on sale: one taken off sale or past its sale time is not in any list the client shows.
        long now = DateTime.Now.ToEpochSeconds();
        if (!UgcMarketRules.CanBuy(ugcItem.Status == UgcMarketListingStatus.Active, ugcItem.ListingEndTime, now, ugcItem.Price)) {
            error = ugcItem.Status != UgcMarketListingStatus.Active || ugcItem.Price < 0 ? PurchaseErrorNotSale : PurchaseErrorNotSaleExpired;
            return null;
        }

        Item? item = session.Field?.ItemDrop.CreateItem(ugcItem.ItemMetadata.Id, rarity);
        if (item == null) {
            Logger.Error("Unable to create Item for {itemId}", ugcItem.ItemMetadata.Id);
            return null;
        }
        if (ugcItem.IsMusicScore) {
            item.Music = ugcItem.MusicScore.ToBoughtCopy();
        } else {
            item.Template = ugcItem.Look;
            item.Blueprint = ugcItem.Blueprint;
        }
        return (ugcItem, item);
    }

    // Whether the stock client shows the price charged for this row, so that another one in the buy is an old page. Not
    // for a row without a sale price (a metadata db from before the ingest filled it): the client gets 0 for it and the
    // list price is charged. Nor for an event price whose product passes 2^31, where the client's int wraps
    // (GetDiscountedPrice, shopeventmanager.cpp:97); any rate is taken as the full 10000 here.
    private static bool ShowsPrice(PremiumMarketItem entry, long price) {
        long salePrice = entry.Metadata.SalePrice;
        return salePrice > 0 && (price == salePrice || entry.ProductType == 8 || salePrice <= int.MaxValue / 10000);
    }

    // How long the price from before a sale event's start or end is still taken. The client changes its price when it is
    // told of the edge, a moment after it, and an open bill keeps the price it was opened with (CMeratMarketBuy::FUN_140d604c0).
    // Chosen here: a minute, and the lower of the two prices is paid, so nobody pays more than the bill or the market says.
    private const int PriceGraceSeconds = 60;

    private static bool WasRecentPrice(GameSession session, PremiumMarketItem entry, long shownPrice) {
        // Only an event changes a price by itself: not a random sale's or a set's, nor a row without a sale price.
        if (entry.ProductType == 8 || entry.IsSet || entry.Metadata.SalePrice <= 0) {
            return false;
        }
        DateTime now = DateTime.Now;
        for (int seconds = 1; seconds <= PriceGraceSeconds; seconds++) {
            if (shownPrice == EventSaleRules.PremiumMarketPrice(entry.Metadata.SalePrice, entry.Metadata.CurrencyType, entry.TabId,
                    session.FindEventAt(GameEventType.PremiumMarketSale, now.AddSeconds(-seconds)))) {
                return true;
            }
        }
        return false;
    }

    private PreparedBuy? PrepareUgcBuy(GameSession session, long id, long shownPrice, out int error) {
        using GameStorage.Request db = session.GameStorage.Context();
        // The item is made before anything is paid; the sale is stored with the payment (the purchase save).
        if (PrepareUgcItem(session, db, id, out error) is not (UgcMarketItem ugcItem, Item item)) {
            return null;
        }
        // The client has a text for buying one's own design (0x90), so the seller's account is refused.
        if (ugcItem.SellerAccountId == session.AccountId) {
            error = PurchaseErrorOwnProduct;
            return null;
        }
        if (ugcItem.Price != shownPrice) {
            error = PurchaseErrorPriceChanged;
            return null;
        }

        error = PurchaseErrorUnknown;
        // The seller's share by the charge table the client shows, at the seller's sales total before this sale.
        return new PreparedBuy([item], ugcItem.Price, MeretMarketCurrencyType.Meret, Payback: false, save => {
            if (UgcMarketManager.RecordSale(save, ugcItem) == null) {
                Logger.Error("Unable to create Sold Ugc Market Entry for {itemId}", ugcItem.Id);
                return false;
            }
            return true;
        });
    }

    // The client's gift switches (feature.xml): it offers a premium gift with Gift and GiftPremium on (features 0x45 and
    // 0x47, FUN_1406a5840, meratmarketbasketinfo.cpp:2539), a design's with Gift and GiftUgc (0x46, FUN_1406a5800). KR has
    // them on, the NA data off.
    private static bool GiftsOn(GameSession session, string kind) {
        FeatureTable features = session.ServerTableMetadata.FeatureTable;
        return features.IsOn("Gift") && features.IsOn(kind);
    }

    // The premium product (or its bigger pack) when the client offers it as a gift: a product of type 1 with the gift
    // flag, and one without a buy limit (CMeratMarketPremiumProduct::IsGiftable, commonfiles/meratmarketbasketinfo.cpp:1384;
    // the bill's row asks it of the product, asbilldata.cpp:424). A pack needs its own flag too.
    private static PremiumMarketItem? GiftableProduct(GameSession session, int premiumMarketId, int childMarketItemId) {
        if (!GiftsOn(session, "GiftPremium")) {
            return null;
        }
        PremiumMarketItem? product = session.GetPremiumMarketItem(premiumMarketId);
        if (product is not { ProductType: 1, Metadata: { Giftable: true, BuyLimitType: CashBuyLimitType.None } }) {
            return null;
        }
        PremiumMarketItem? entry = childMarketItemId == 0 ? product : session.GetPremiumMarketItem(premiumMarketId, childMarketItemId);
        return entry is { ProductType: 1, Metadata.Giftable: true } ? entry : null;
    }

    // A design or premium product bought for another player: the item goes to the receiver's mailbox in a system mail with
    // the client's gift texts (s_meratmarket_gift_mail_*), and the receiver's channel shows the gift notice (Mail 0x16).
    // Returns 0, or the error code for OnBuyFailed.
    private int Gift(GameSession session, int premiumMarketId, int childMarketItemId, long ugcItemId, string receiverName, string message, byte payType,
                     long shownPrice) {
        PremiumMarketItem? premium = ugcItemId > 0 ? null : GiftableProduct(session, premiumMarketId, childMarketItemId);
        if (ugcItemId > 0 ? !GiftsOn(session, "GiftUgc") : premium == null) {
            return PurchaseErrorGiftCannot;
        }
        MeretMarketCurrencyType currency = premium?.Metadata.CurrencyType ?? MeretMarketCurrencyType.Meret;
        if (payType != PayType(currency)) {
            return PurchaseErrorPriceType;
        }
        // The message goes into the receiver's mail; the bill dialog's gift box sets no length the C++ shows
        // (UIMarketBillDialog, uimarketbilldialog.cpp:915), so the mail's own content cap bounds it. Before, any length was stored.
        if (message.Length > MailRules.MaxContentLength) {
            return PurchaseErrorUnknown;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        (long AccountId, long CharacterId, string Name)? receiver = string.IsNullOrWhiteSpace(receiverName) ? null : db.FindCharacterByName(receiverName, skipPendingDelete: true);
        if (receiver == null) {
            return PurchaseErrorGiftNoUser;
        }
        if (receiver.Value.AccountId == session.AccountId) {
            return PurchaseErrorGiftSameAccount;
        }

        Item item;
        long price;
        Func<GameStorage.Request, bool> recordSale;
        UgcMarketItem? design = null;
        if (premium != null) {
            // What the buyer's own buy checks, for the buyer: the bill opens only for a product they can buy
            // (CanBuyProduct, uimeratmarketcommon.cpp:1180).
            if (PreparePremiumBuy(session, premiumMarketId, childMarketItemId, shownPrice, out int buyError, gift: true) is not { Items: [Item bought] } buy) {
                return buyError;
            }
            (item, price, recordSale) = (bought, buy.Price, buy.RecordSale);
        } else {
            if (PrepareUgcItem(session, db, ugcItemId, out int prepareError) is not (UgcMarketItem ugcItem, Item made)) {
                return prepareError;
            }
            if (ugcItem.SellerAccountId == session.AccountId) {
                return PurchaseErrorGiftOwnProduct;
            }
            if (ugcItem.Price != shownPrice) {
                return PurchaseErrorPriceChanged;
            }
            design = ugcItem;
            (item, price, recordSale) = (made, ugcItem.Price, save => UgcMarketManager.RecordSale(save, ugcItem) != null);
        }
        if (currency == MeretMarketCurrencyType.Meret && session.Currency.CanAddMeret(-price) != -price) {
            return PurchaseErrorLackMeret;
        }

        long receiverId = receiver.Value.CharacterId;
        // The price is held, and the gift mail with its item, the sale's row and the buyer's wallet are stored in
        // one transaction (TrySavePurchase); a gift that is not stored gives nothing and the price back. Before, the
        // mail and the sale were stored at once and the wallet after them, so a crash in between delivered the gift
        // and gave the merets back.
        long mesoSends = session.Currency.MesoSends;
        StringCode payResult = Pay(session, price, currency, notify: false);
        if (payResult != StringCode.s_empty_string) {
            return PayError(session, payResult);
        }
        Mail? mail = null;
        bool stored = session.TrySavePurchase(save => {
            mail = WriteGiftMail(save, receiverId, session.PlayerName, message, item);
            return mail != null && recordSale(save);
        }, undo: () => Settle(session, price, currency, stored: false, mesoSends)); // before the account lock is given back
        if (!stored || mail == null) {
            Logger.Error("Unable to deliver gift {Product} to {CharacterId}", ugcItemId > 0 ? ugcItemId : premium!.Id, receiverId);
            return PurchaseErrorUnknown;
        }
        Settle(session, price, currency, stored: true, mesoSends);

        Item gifted = mail.Items[0];
        session.World.NotifyMail(new MailNotificationRequest {
            CharacterId = receiverId,
            MailId = mail.Id,
            Gift = new MailGift {
                Sender = session.PlayerName,
                ItemId = gifted.Id,
                Rarity = gifted.Rarity,
                Amount = gifted.Amount,
                UgcUrl = design?.Look.Url ?? string.Empty,
                UgcTitle = design?.Name ?? string.Empty,
            },
        });
        return 0;
    }

    // The gift mail: from s_meratmarket_gift_mail_sender, titled with the item, the content with the buyer's name
    // and the gift message. Null when the mail or its item row cannot be written.
    internal static Mail? WriteGiftMail(GameStorage.Request db, long receiverId, string buyerName, string message, Item item) {
        var mail = new Mail {
            ReceiverId = receiverId,
            Type = MailType.System,
            TitleArgs = [
                ("item", $"{item.Id}"),
            ],
            ContentArgs = [
                ("str", SecurityElement.Escape(buyerName) ?? string.Empty),
                ("str", SecurityElement.Escape(message) ?? string.Empty),
            ],
        };
        mail.SetTitle(StringCode.s_meratmarket_gift_mail_title);
        mail.SetContent(StringCode.s_meratmarket_gift_mail_content);
        mail.SetSenderName(StringCode.s_meratmarket_gift_mail_sender);

        Mail? written = db.CreateMail(mail);
        if (written == null) {
            return null;
        }
        item.Slot = -1;
        Item? row = db.CreateItem(written.Id, item);
        if (row == null) {
            // The failed item row is still tracked and would fail the delete; dropped, the mail goes.
            db.DiscardChanges();
            db.DeleteMail(written.Id, receiverId);
            return null;
        }
        written.Items.Add(row);
        return written;
    }

    // The mail of a bought item the bag does not take, as ItemManager.MailItem writes it, inside the caller's
    // transaction. Null when the mail or its item row cannot be written.
    private static Mail? WriteBoughtMail(GameStorage.Request db, long characterId, Item item) {
        Mail? written = db.CreateMail(new Mail {
            Type = MailType.System,
            ReceiverId = characterId,
            Content = "50000000", // id from string/en/systemmailcontentna.xml
        });
        if (written == null) {
            return null;
        }
        item.Slot = -1;
        Item? row = db.CreateItem(written.Id, item);
        if (row == null) {
            return null;
        }
        written.Items.Add(row);
        return written;
    }

    private void HandleFeatured(GameSession session, IByteReader packet) {
        byte section = packet.ReadByte();
        byte tabId = packet.ReadByte();

        IList<MarketItem> entries = ToMarketSection(section) switch {
            MeretMarketSection.All => session.GetPremiumMarketItems(tabId).Cast<MarketItem>().ToList(),
            MeretMarketSection.Premium => session.GetPremiumMarketItems(tabId).Cast<MarketItem>().ToList(),
            MeretMarketSection.Ugc => [],
            MeretMarketSection.RedMeret => [],
            _ => [],
        };
        if (section == 0) {
            IList<SystemBanner> banners = session.GetSystemBanners();
            entries = entries.Where(entry => entry is not PremiumMarketItem premium || DrawsOnHomePage(premium, banners)).ToList();
        }

        // Featured page needs a multiple of 2 slots. Add to the entries total if odd number.
        byte marketSlots = (byte) (entries.Count % 2 == 0 ? entries.Count : (byte) (entries.Count + 1));
        session.Send(MeretMarketPacket.FeaturedPremium(section, tabId, marketSlots, entries, RandomPickLookup(session), CountLookup(session)));
    }

    private void HandleOpenUgcShop(GameSession session) {
        if (CharacterLimits.RefuseMarketSearch(session, Environment.TickCount64)) {
            session.Send(MeretMarketPacket.FeaturedUgc([], []));
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();

        ICollection<UgcMarketItem> newItems = db.GetUgcMarketNewItems();
        ICollection<UgcMarketItem> promoItems = db.GetUgcMarketPromotedItems();
        session.Send(MeretMarketPacket.FeaturedUgc(promoItems, newItems));
    }

    private const byte BlueprintPageSize = 0x12;

    private void HandleFindItem(GameSession session, IByteReader packet) {
        bool premium = packet.ReadBool();
        // The client sends the id as a long for both kinds (CMeratMarketMan::SendMeretMarketMode29).
        long id = packet.ReadLong();
        // Set when the blueprint market dialog asks; that dialog only shows the blueprint page reply,
        // the market dialog only the search page reply.
        bool blueprintDialog = packet.ReadBool();

        MarketItem? marketItem;
        if (premium) {
            if (id is < int.MinValue or > int.MaxValue) {
                return;
            }
            marketItem = session.GetPremiumMarketItem((int) id);
        } else if (CharacterLimits.RefuseLookup(session, Environment.TickCount64)) {
            return;
        } else {
            using GameStorage.Request db = session.GameStorage.Context();
            marketItem = db.GetUgcMarketItem(id);
        }
        if (marketItem is null) {
            return;
        }

        // The blueprint page carries a page size of 18, as KMS2 answers (0x1c 01000000 01000000 12 01000000)
        // though the dialog's own searches ask for 8: with 1 the one item fills the page
        // (CMeratMarketMan::OnBlueprintPage), so the page is not the end page (isEndPage false,
        // UIBlueprintMarketDialog::ShowSearchResult) and the dialog offers a next page.
        Func<int, RandomSalePick?> randomPick = RandomPickLookup(session);
        session.Send(blueprintDialog
            ? MeretMarketPacket.LoadBlueprints([marketItem], 1, BlueprintPageSize, 1, randomPick, CountLookup(session))
            : MeretMarketPacket.LoadItems([marketItem], 1, 1, randomPick, CountLookup(session)));
    }

    private void HandleSearch(GameSession session, IByteReader packet) {
        MeretMarketSearch meretMarketSearch = packet.ReadClass<MeretMarketSearch>();

        MeretMarketSection section = ToMarketSection(packet.ReadByte());

        (ICollection<MarketItem> entries, int totalItems) = AnswerSearch(session, meretMarketSearch, section);

        session.Send(MeretMarketPacket.LoadItems(entries, totalItems, meretMarketSearch.Page, RandomPickLookup(session), CountLookup(session)));
    }

    private void HandleBlueprintSearch(GameSession session, IByteReader packet) {
        MeretMarketSearch meretMarketSearch = packet.ReadClass<MeretMarketSearch>();

        (ICollection<MarketItem> entries, int totalItems) = AnswerSearch(session, meretMarketSearch, MeretMarketSection.Ugc);

        session.Send(MeretMarketPacket.LoadBlueprints(entries, totalItems, meretMarketSearch.ItemsPerPage, meretMarketSearch.Page));
    }

    // A home page product (section 0, UIMeratMarketDialog::FillBannerProducts kind 2) draws its cell from a background:
    // the product's bg number (CDBPremiumProduct +0x9c, the BannerTag the server writes) picks the cell art "bg{n}"
    // (ASMeratMarketLimitedProduct::vfunc_1, asitemslot.cpp:2209-2230). With bg 0 the client links the system banner
    // named by the product's category (the Banner string) and draws its image; with no such banner the cell is drawn
    // with no background, a blank grey slot. Such a product is left off the page.
    internal static bool DrawsOnHomePage(PremiumMarketItem item, IEnumerable<SystemBanner> banners) {
        if (item.Metadata.BannerTag != MeretMarketBannerTag.None) {
            return true;
        }
        return item.Metadata.Banner.Length > 0 &&
               banners.Any(banner => banner.Name == item.Metadata.Banner && banner.Url.Length > 0);
    }

    private static MeretMarketSection ToMarketSection(byte section) {
        return section switch {
            0 => MeretMarketSection.All,
            1 => MeretMarketSection.Premium,
            2 => MeretMarketSection.RedMeret,
            3 => MeretMarketSection.Ugc,
            _ => MeretMarketSection.All,
        };
    }

    #region Helpers
    // A search past the rate limit finds nothing: the client waits for a page, and an empty one ends its wait.
    private (ICollection<MarketItem> Entries, int Total) AnswerSearch(GameSession session, MeretMarketSearch search, MeretMarketSection section) =>
        CharacterLimits.RefuseMarketSearch(session, Environment.TickCount64) ? ([], 0) : SearchPage(session, search, section);

    // The listings a search answers (PageRange) and how many it finds in all. The designs are counted, ordered and cut
    // in the database, so only the ones on the page are read; the premium products are in memory.
    internal (ICollection<MarketItem> Entries, int Total) SearchPage(GameSession session, MeretMarketSearch search, MeretMarketSection section) {
        int[] tabIds = [];
        bool sortGender = false;
        bool sortJob = false;
        if (search.TabId is not 1) {
            if (!GetTab(section, search.TabId, out MeretMarketCategoryTable.Tab? tab)) {
                return ([], 0);
            }
            // get any sub tabs
            tabIds = new[] {
                search.TabId,
            }.Concat(tab.SubTabIds).ToArray();
            sortGender = tab.SortGender;
            sortJob = tab.SortJob;
        }

        bool Offered(ItemMetadata item) => IsFor(item, search.Gender, search.Job);
        string? text = string.IsNullOrWhiteSpace(search.SearchString) ? null : search.SearchString;
        (int skip, int take) = PageRange(search.StartPage, search.ItemsPerPage);

        var premium = new List<MarketItem>();
        if (section != MeretMarketSection.Ugc) {
            IEnumerable<MarketItem> items = session.GetPremiumMarketItems(tabIds);
            if (text != null) {
                items = FilterByString(items, text, session.TableMetadata.ItemNameTable);
            }
            premium.AddRange(items.Where(item => Offered(item.ItemMetadata)));
        }
        if (section is MeretMarketSection.Premium or MeretMarketSection.RedMeret) {
            return (Sort(premium, search.SortBy, sortJob, sortGender).Skip(skip).Take(take).ToList(), premium.Count);
        }

        using GameStorage.Request db = session.GameStorage.Context();
        List<(ItemMetadata Item, int Count)> designs = db.CountUgcMarketItems(text, tabIds).Where(entry => Offered(entry.Item)).ToList();
        int total = premium.Count + designs.Sum(entry => entry.Count);
        if (take == 0 || skip >= total) {
            return ([], total);
        }

        // Up to premium.Count of the entries before the page can be products, so the designs on it start at least at
        // skip - premium.Count: from there on they are sorted together with the products.
        int first = Math.Max(0, skip - premium.Count);
        List<UgcMarketItem> order = db.GetUgcMarketOrder(text, tabIds, ItemGroups(designs.Select(entry => entry.Item), sortJob, sortGender),
            search.SortBy, first, skip - first + take);
        List<MarketItem> page = Sort(order.Concat(premium), search.SortBy, sortJob, sortGender).Skip(skip - first).Take(take).ToList();

        Dictionary<long, UgcMarketItem> listings = db.GetUgcMarketItems(page.OfType<UgcMarketItem>().Select(item => item.Id).ToArray());
        var entries = new List<MarketItem>();
        foreach (MarketItem item in page) {
            if (item is not UgcMarketItem design) {
                entries.Add(item);
            } else if (listings.TryGetValue(design.Id, out UgcMarketItem? listing)) { // else removed since
                entries.Add(listing);
            }
        }
        return (entries, total);
    }

    // The item ids in the order Sort puts equal listings of a tab in: by job, then by gender, where the tab sorts by them.
    private static List<int[]> ItemGroups(IEnumerable<ItemMetadata> items, bool sortJob, bool sortGender) =>
        items.GroupBy(item => (sortJob ? string.Join(',', item.Limit.JobLimits.Select(job => (int) job)) : "", sortGender ? item.Limit.Gender : default))
            .Select(group => group.ToArray())
            .OrderBy(group => sortJob ? group[0].Limit.JobLimits : [], JobOrder)
            .ThenBy(group => sortGender ? group[0].Limit.Gender : default)
            .Select(group => group.Select(item => item.Id).ToArray())
            .ToList();

    // Job by job; an item for every job (no limit) comes first.
    private static readonly Comparer<JobCode[]> JobOrder = Comparer<JobCode[]>.Create((left, right) => {
        for (int i = 0; i < Math.Min(left.Length, right.Length); i++) {
            int order = left[i].CompareTo(right[i]);
            if (order != 0) {
                return order;
            }
        }
        return left.Length.CompareTo(right.Length);
    });

    private bool GetTab(MeretMarketSection section, int tabId, [NotNullWhen(true)] out MeretMarketCategoryTable.Tab? tab) {
        if (section == MeretMarketSection.All) {
            foreach ((int sectionId, IReadOnlyDictionary<int, MeretMarketCategoryTable.Tab> dictionary) in TableMetadata.MeretMarketCategoryTable.Entries) {
                if (dictionary.TryGetValue(tabId, out tab)) {
                    return true;
                }
            }
        } else {
            return TableMetadata.MeretMarketCategoryTable.Entries.TryGetValue((int) section, tabId, out tab);
        }

        tab = null;
        return false;
    }

    // With notify false the price is held: nothing is sent until Settle shows the take or gives it back.
    private static StringCode Pay(GameSession session, long price, MeretMarketCurrencyType currencyType, bool notify = true) {
        switch (currencyType) {
            case MeretMarketCurrencyType.Meso:
                if (!session.Currency.TryTakeMeso(price, notify)) {
                    return StringCode.s_err_lack_meso;
                }
                return StringCode.s_empty_string;
            case MeretMarketCurrencyType.Meret:
                if (!session.Currency.TryTakeMeret(price, notify)) {
                    return StringCode.s_err_lack_merat;
                }
                return StringCode.s_empty_string;
            case MeretMarketCurrencyType.RedMeret:
                // Pay type 2 is the client's currency 9, red merets only (FUN_14069c3e0, meratmarketbasketinfo.cpp:217).
                if (!session.Currency.TryTakeGameMeret(price, notify)) {
                    return StringCode.s_err_lack_merat_red;
                }
                return StringCode.s_empty_string;
            default:
                return StringCode.s_err_lack_money;
        }
    }

    // Ends a held Pay: once what was paid for is stored, the take is shown (and counted for use_merat); otherwise the
    // price goes back (mesos silently unless a meso packet went out since mesoSends).
    private static void Settle(GameSession session, long price, MeretMarketCurrencyType currencyType, bool stored, long mesoSends) {
        switch (currencyType) {
            case MeretMarketCurrencyType.Meso:
                if (stored) {
                    session.Currency.NotifyMeso();
                } else {
                    session.Currency.ReturnHeldMeso(price, mesoSends);
                }
                return;
            case MeretMarketCurrencyType.Meret:
                if (stored) {
                    session.Currency.NotifyMeretTaken(price);
                } else {
                    session.Currency.ReturnMeret(price);
                }
                return;
            case MeretMarketCurrencyType.RedMeret:
                if (stored) {
                    session.Currency.NotifyGameMeretTaken(price);
                } else {
                    session.Currency.ReturnGameMeret(price);
                }
                return;
        }
    }

    // GenderFilterFlag.None means no genders are eligible, JobFilterFlag.None no jobs.
    internal static bool IsFor(ItemMetadata item, GenderFilterFlag gender, JobFilterFlag job) {
        if (gender != GenderFilterFlag.All && (gender & item.Limit.Gender.FilterFlag()) == GenderFilterFlag.None) {
            return false;
        }
        return item.Limit.JobRecommends.Length == 0 || item.Limit.JobRecommends.Contains(JobCode.None) ||
               (job & item.Limit.JobRecommends.FilterFlags()) != JobFilterFlag.None;
    }

    // The client sends the typed words as they are and shows a product by its own item table's name, so a product is
    // found by each of its item's names (ItemNameTable).
    internal static IEnumerable<MarketItem> FilterByString(IEnumerable<MarketItem> items, string searchString, ItemNameTable names) {
        string letters = ItemNameTable.Letters(searchString);
        return items.Where(item => item is UgcMarketItem ugc
            ? ugc.HasText(searchString)
            : names.HasText(item.ItemMetadata, letters));
    }

    // The client's sort names (asbilldata.cpp:32): 1 Buy, 5 ChartOrder, 6 BuyTotal. ChartOrder is the shop table's own
    // order: shop_merat_custom has no chartOrder column and its rows run by id, so premium products go by id and
    // designs, which have no table order, follow by sales. 1 and 6 both go by sales: only one count is kept and the
    // client names no time window for either.
    internal static IEnumerable<MarketItem> Sort(IEnumerable<MarketItem> entries, MeretMarketSort sort, bool sortJob, bool sortGender) {
        if (sortGender) {
            entries = entries.OrderBy(item => item.ItemMetadata.Limit.Gender);
        }
        if (sortJob) {
            entries = entries.OrderBy(item => item.ItemMetadata.Limit.JobLimits, JobOrder);
        }

        switch (sort) {
            case MeretMarketSort.MostRecent:
                return entries.OrderByDescending(entry => entry.CreationTime);
            case MeretMarketSort.PriceHighest:
                return entries.OrderByDescending(entry => entry.Price);
            case MeretMarketSort.PriceLowest:
                return entries.OrderBy(entry => entry.Price);
            case MeretMarketSort.MostPopularPremium:
                return entries.OrderBy(entry => entry is PremiumMarketItem ? 0 : 1)
                    .ThenBy(entry => entry is PremiumMarketItem premium ? premium.Id : 0)
                    .ThenByDescending(entry => entry.SalesCount);
            case MeretMarketSort.MostPopularUgc:
            case MeretMarketSort.TopSeller:
                return entries.OrderByDescending(entry => entry.SalesCount);
            case MeretMarketSort.None:
            default:
                return entries;
        }
    }

    // The client's search condition always asks 0x12 items a page (CMeratMarketSchCond's constructor,
    // meratmarketbasketinfo.cpp:1793, and UIMeratMarketDialog, uimeratmarketdialog.cpp:6647).
    public const int MaxItemsPerPage = 0x12;

    // The entries a search answers: the five pages from startPage, at most MaxItemsPerPage a page (a larger page byte is
    // not the client's and answered as the client's page size). The offset is long math, so a large startPage gives no
    // entries instead of wrapping to an earlier page.
    internal static (int Skip, int Take) PageRange(int startPage, int itemsPerPage) {
        const int numPages = 5;
        int perPage = Math.Min(itemsPerPage, MaxItemsPerPage);
        long offset = ((long) startPage - 1) * perPage;
        long take = numPages * perPage + Math.Min(0, offset);
        if (offset > int.MaxValue || take <= 0) {
            return (0, 0);
        }
        return ((int) Math.Max(0, offset), (int) take);
    }
    #endregion

    // Client CMeratMarketMan::SendMeretMarketMode19 (meratmarketman.cpp:513): the free first relist of an expired
    // listing, sent by OnAskRemoveSale (uimeratmarketdialog.cpp:4724) once the seller accepts box 0xa37,
    // s_meratmarket_free_resale_confirm. The remove button offers it only for an expired listing of kind 3
    // (OnClickRemoveSale, :4490); any other expired listing opens the paid resale form (18).
    private void HandleFreeRelist(GameSession session, IByteReader packet) {
        long ugcMarketItemId = packet.ReadLong();
        if (DesignLabRules.RefusesTransfer(session)) {
            session.Send(MeretMarketPacket.Error((byte) Command.FreeRelist, MeretMarketError.Common, ugcId: ugcMarketItemId));
            return;
        }
        int? error = session.UgcMarket.FreeRelist(ugcMarketItemId, Constants.UGCShopSaleDay);
        if (error != null) {
            session.Send(MeretMarketPacket.Error((byte) Command.FreeRelist, error.Value, ugcId: ugcMarketItemId));
        }
    }

    // Client CMeratMarketMan::SendMeretMarketMode32/33 (meratmarketman.cpp:661/675): products by id, at most 20,
    // sent when a chat item link carries several market serials (UIMeratMarketDialog::OnSearchItemLink,
    // uimeratmarketdialog.cpp:3723). The client reads the answers 0x20 and 0x21 as a search page
    // (meratmarketman.cpp:2735, 2742). Only what the market pages would offer is listed: a premium item inside its
    // sale window and an active listing whose time has not run out; any other id is left out.
    private const int MaxProductsById = 20;

    private void HandleLoadPremiumById(GameSession session, IByteReader packet) {
        int count = packet.ReadInt();
        if (count < 0 || count > MaxProductsById) {
            return;
        }
        var items = new List<MarketItem>();
        for (int i = 0; i < count; i++) {
            PremiumMarketItem? item = session.GetPremiumMarketItem(packet.ReadInt());
            if (item != null && OnSale(item)) {
                items.Add(item);
            }
        }
        session.Send(MeretMarketPacket.PremiumById(items, RandomPickLookup(session), CountLookup(session)));
    }

    private void HandleLoadUgcById(GameSession session, IByteReader packet) {
        int count = packet.ReadInt();
        if (count < 0 || count > MaxProductsById) {
            return;
        }
        var ids = new long[count];
        for (int i = 0; i < count; i++) {
            ids[i] = packet.ReadLong();
        }

        if (CharacterLimits.RefuseLookup(session, Environment.TickCount64)) {
            session.Send(MeretMarketPacket.UgcById([]));
            return;
        }

        long now = DateTime.Now.ToEpochSeconds();
        var items = new List<MarketItem>();
        using (GameStorage.Request db = session.GameStorage.Context()) {
            foreach (long id in ids) {
                UgcMarketItem? item = db.GetUgcMarketItem(id);
                if (item is { Status: UgcMarketListingStatus.Active } && item.ListingEndTime > now) {
                    items.Add(item);
                }
            }
        }
        session.Send(MeretMarketPacket.UgcById(items));
    }

    // The premium sale window; 0 leaves that end open.
    private static bool OnSale(PremiumMarketItem item) => SaleError(item.Metadata.SaleStartTime, item.Metadata.SaleEndTime, DateTime.Now.ToEpochSeconds()) == 0;

    // 0 inside the sale window; before its start the product is not on sale (0x6A), after its end its sale has
    // ended (0xAC, s_meratmarket_error_not_sale_expired).
    internal static int SaleError(long saleStart, long saleEnd, long now) {
        if (saleStart != 0 && saleStart > now) {
            return PurchaseErrorNotSale;
        }
        if (saleEnd != 0 && saleEnd < now) {
            return PurchaseErrorNotSaleExpired;
        }
        return 0;
    }

    // A failed payment: too few merets is the client's own error (0x88, its box opens the charge page); any other
    // currency keeps its notice box and the generic error.
    private static int PayError(GameSession session, StringCode payResult) {
        if (payResult == StringCode.s_err_lack_merat) {
            return PurchaseErrorLackMeret;
        }
        session.Send(NoticePacket.MessageBox(payResult));
        return PurchaseErrorUnknown;
    }

    // The random-sale notices. UIMeratMarketDialog::SendRandomSaleRequest (uimeratmarketdialog.cpp:2801) runs on
    // every bill open (OnClickBuy, :3844) and sends one of 111 (a type 6 product), 115 (types 7 and 8) or 118 (any
    // other product); the bill payment sends 112 (type 6) or 116 (types 7 and 8, uimeratmarketcommon.cpp:560/583)
    // before the purchase itself (30). The client reads no reply to any of them, and no KR shop row is of type 6, 7
    // or 8 (shop_merat and shop_merat_custom carry no type and the server writes none), so each is only logged.

    // 111 at the bill open and 112 at its payment, for a type 6 product: the product, the pick's fields as the
    // client holds them and the sale price.
    private void HandleRandomSaleBuy(GameSession session, IByteReader packet, Command command) {
        int productId = packet.ReadInt();
        byte arg1 = packet.ReadByte();
        byte arg2 = packet.ReadByte();
        int remainCount = packet.ReadInt();
        long remainSeconds = packet.ReadLong();
        long salePrice = packet.ReadLong();
        Logger.Debug("MeretMarket {Command}: random-sale notice for product {ProductId}, no reply", command, productId);
    }

    // 114 (UIMeratMarketDialog::OnClickRandomSalePick, uimeratmarketdialog.cpp:3867-3895): a type 8 (random discount)
    // product with no live pick today asks for one. Answered with 0x72 (CMeratMarketMan::OnRandomCouponPick,
    // meratmarketman.cpp:2581: id, sale id, rate, effect level, day), which opens UIRandomCoupon. Type 7 (random
    // payback) payback delivery is not implemented, so type 7 requests are refused cleanly without a pick. Refused
    // requests (unknown product, unsupported/wrong type, off sale, or already picked today) send nothing and mutate no state.
    private void HandleRandomSaleCreate(GameSession session, IByteReader packet) {
        int productId = packet.ReadInt();
        byte type = packet.ReadByte();
        if (type != 8) {
            Logger.Debug("MeretMarket random-sale pick for product {ProductId} type {Type}: unsupported type, no reply", productId, type);
            return;
        }
        PremiumMarketItem? item = session.GetPremiumMarketItem(productId);
        DateTime now = Clock();
        if (item == null || item.ProductType != type || SaleError(item.Metadata.SaleStartTime, item.Metadata.SaleEndTime, now.ToEpochSeconds()) != 0) {
            Logger.Debug("MeretMarket random-sale pick for product {ProductId} type {Type}: no eligible random-sale product, no reply", productId, type);
            return;
        }
        if (!CashTestCatalog.TryCreateRandomSalePick(session.AccountId, item.Id, now, RandomPicker, out RandomSalePick pick)) {
            Logger.Debug("MeretMarket random-sale pick for product {ProductId} type {Type}: active pick already exists today, no reply", productId, type);
            return;
        }
        session.Send(MeretMarketPacket.RandomCouponPick(item.Id, pick));
    }

    // 115 at the bill open (uimeratmarketdialog.cpp:2825/2834) and 116 at its payment (uimeratmarketcommon.cpp:583),
    // for a type 7 or 8 product: the product, the pick's rate and the notice string the client shows with it.
    private void HandleRandomSaleNotice(GameSession session, IByteReader packet, Command command) {
        int productId = packet.ReadInt();
        int rate = packet.ReadInt();
        int notice = packet.ReadInt();
        Logger.Debug("MeretMarket {Command}: random-sale notice for product {ProductId}, no reply", command, productId);
    }

    // 118 (uimeratmarketdialog.cpp:2843): the bill of any other product opened, so this comes with every ordinary
    // premium purchase: the product and an int the client keeps with it.
    private void HandleRandomSaleRequestOther(GameSession session, IByteReader packet) {
        int productId = packet.ReadInt();
        int arg = packet.ReadInt();
        Logger.Debug("MeretMarket bill opened for product {ProductId}, no reply", productId);
    }

    // 201, a bare mode byte, sent only by the GM command RequestSaleMarket (CUserCommandCli::RequestSaleMarket,
    // usercommandcli.cpp:952, for a GM level of 50 or more). The client has no reader for a 201 answer
    // (CMeratMarketMan::OnMeretMarket): the `c9 00000000` KMS2 sent in each login burst, unasked, is dropped by
    // the client, so the request is only logged.
    private void HandleRequestSaleMarket(GameSession session) {
        Logger.Debug("MeretMarket RequestSaleMarket from {CharacterId}: the client reads no answer, none sent", session.CharacterId);
    }
}
