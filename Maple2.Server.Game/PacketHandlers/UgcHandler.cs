using Grpc.Core;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Ugc;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;


namespace Maple2.Server.Game.PacketHandlers;

public class UgcHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Ugc;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required WebStorage WebStorage { private get; init; }
    public required ItemMetadataStorage ItemMetadata { private get; init; }
    public required TableMetadataStorage TableMetadata { private get; init; }
    public required WorldClient World { private get; init; }
    // ReSharper restore All
    #endregion

    private enum Command : byte {
        UploadFailed = 0,
        Upload = 1,
        Confirmation = 3,
        ProfilePicture = 11,
        WeddingProfile = 12,
        LoadBanners = 18,
        ReserveBanner = 19,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.UploadFailed:
                // One byte. See UgcFeeBook: the fee of this character's paid, unfinished upload goes
                // back once; with nothing pending the request does nothing.
                GiveBack(session, session.UgcFees.TakeBack(session.CharacterId));
                return;
            case Command.Upload:
                HandleUpload(session, packet);
                return;
            case Command.Confirmation:
                HandleConfirmation(session, packet);
                return;
            case Command.ProfilePicture:
                HandleProfilePicture(session, packet);
                return;
            case Command.LoadBanners:
                HandleLoadBanners(session);
                return;
            case Command.ReserveBanner:
                HandleReserveBanner(session, packet);
                return;
            case Command.WeddingProfile:
                // CUgcManager::SendUGCMode12 (ugcmanager_4.cpp:1527): the path the web server answered for the
                // wedding profile picture upload (kind 10), sent with no reply awaited.
                session.Marriage.SetWeddingProfile(packet.ReadUnicodeString());
                return;
        }
    }

    private void HandleUpload(GameSession session, IByteReader packet) {
        // CUgcManager::SendUGCMode1: the item uid of the upload control, the upload head, then the data of the kind.
        packet.ReadLong();
        UgcUploadHeader info = UgcUploadHeader.Read(packet);

        // The client has one upload at a time: a paid one that never finished is given back before
        // the next is charged, so a retry costs the fee once.
        GiveBack(session, session.UgcFees.TakeBack(session.CharacterId));

        // The client locks its upload when it sends this (CUgcManager::LockForUpload) and refuses every later upload
        // as already running until an upload reply or Ugc 0 unlocks it (FUN_14188f450 ends in UnlockUpload), so
        // every refusal below answers with Ugc 0.
        UgcError error = info.Type switch {
            UgcType.Item or UgcType.Furniture or UgcType.Mount => UploadItem(session, packet, info.Type),
            UgcType.Banner => UploadBanner(session, packet),
            UgcType.GuildEmblem => UploadGuildEmblem(session, packet),
            UgcType.GuildBanner => UploadGuildBanner(session, packet),
            UgcType.LayoutBlueprint => UploadLayoutBlueprint(session, packet),
            _ => UnimplementedUpload(info.Type),
        };
        if (error != UgcError.none) {
            session.Send(UgcPacket.Error(info.Type, error));
        }
    }

    private UgcError UnimplementedUpload(UgcType type) {
        Logger.Information("Unimplemented Ugc Type: {type}", type);
        return UgcError.Refused;
    }

    // Stores the fee of an upload whose design was just written (the item or cube row, the banner slots): the fee was
    // taken in memory only at the upload (the wallet, or the design voucher in the bag), and the design's rows are
    // written at once, so a crash before the next session save kept the design and gave the fee back. The currency is
    // stored now (SavePurchase), with the bag when a voucher paid. A failed store is logged; the next save stores it.
    // A meret fee counts as spent (use_merat) here, once the design is made: counted at the upload, a failed upload
    // (mode 0) gave the merets back and the count stayed, so upload and fail in a loop raised it for nothing.
    // The coupon taken is put on the bag's delete list and stored with the bag: a whole stack taken still had the
    // character's row, which no bag save writes once it left the bag.
    private void StoreFee(GameSession session, UgcPendingFee fee) {
        if (fee.TakenVoucher != null) {
            session.Item.Inventory.Discard(fee.TakenVoucher);
        }
        bool stored = fee.VoucherItemId != 0 ? session.SavePurchase(save => session.Item.Inventory.Save(save)) : session.SavePurchase();
        if (!stored) {
            Logger.Error("UGC fee of {UgcUid} for {CharacterId} not stored now, left to the next save", fee.UgcUid, session.CharacterId);
        }
        if (fee.VoucherItemId == 0 && fee.Currency is MeretMarketCurrencyType.Meret or MeretMarketCurrencyType.RedMeret) {
            session.Currency.ReportMeretSpent(-fee.Amount);
        }
    }

    // Gives a fee back and drops what the upload staged: the item, and the banner designs of the
    // upload that have no picture, on the banner they were staged on, which may be on a field the
    // character has left (their slots stay reserved for the character).
    private void GiveBack(GameSession session, UgcPendingFee? fee) {
        if (fee == null) {
            return;
        }

        if (session.StagedUgcItem?.Template?.Id == fee.UgcUid) {
            session.StagedUgcItem = null;
        }
        if (session.StagedBanner != null) {
            lock (session.StagedBanner.Slots) {
                UgcRules.ClearStagedBanner(session.StagedBanner.Slots, fee.UgcUid, session.CharacterId);
            }
            session.StagedBanner = null;
        }

        if (fee.VoucherItemId != 0) {
            // The coupon taken comes back as it was: the same item, with its binding and expiry (its uid too when it
            // was a whole stack). Before, a new coupon was made (full expiry, unbound, a second row while the taken
            // one was not yet stored as gone). It comes back in a slot of its own, never merged into a stack (a stack
            // at its slot max went over it). It is stored with the bag in one save: the stack it was taken from is
            // stored lowered with it (the coupon's row alone kept the stored stack whole, one coupon more after a
            // stop). A full bag mails it with the bag.
            // Before, the stack it was taken from was kept and the amount added back to it: a stack the player had
            // stored, sold or dropped in between came back whole, under the same item as the storage's.
            Item? coupon = fee.TakenVoucher;
            if (coupon == null) {
                Logger.Error("Failed to give back design coupon {ItemId} to {CharacterId}", fee.VoucherItemId, session.CharacterId);
                return;
            }
            if (session.Item.Inventory.PutBack([(coupon, coupon.Amount)])) {
                if (!session.SavePurchase(save => session.Item.Inventory.Save(save))) {
                    Logger.Warning("Design coupon {ItemId} of {CharacterId} given back, its row left to the next save", fee.VoucherItemId, session.CharacterId);
                }
            } else if (!session.Item.MailWithBag(coupon)) {
                Logger.Error("Failed to give back design coupon {ItemId} to {CharacterId}", fee.VoucherItemId, session.CharacterId);
            }
            return;
        }
        switch (fee.Currency) {
            case MeretMarketCurrencyType.Meso:
                session.Currency.ChangeMeso(fee.Amount);
                break;
            case MeretMarketCurrencyType.Meret:
                session.Currency.ChangeMeret(fee.Amount);
                break;
            case MeretMarketCurrencyType.RedMeret:
                session.Currency.ChangeGameMeret(fee.Amount);
                break;
        }
        // The refund is stored now, as the fee is (StoreFee): a session save between the upload and here may have
        // stored the charge, and a crash before the next save kept it. A failed store is tried once more 2 s later
        // (SaveRefund), then left to the next save.
        if (!session.SaveRefund()) {
            Logger.Warning("UGC fee refund of {UgcUid} for {CharacterId} not stored now, tried again later", fee.UgcUid, session.CharacterId);
        }
    }

    // The client's lack text (ShowLackCurrencyMessage, uicommon.cpp:1083-1105): currencies 3 and 10 share the
    // plain meret text, 9 has the red one.
    private static StringCode LackText(UgcUploadPayment.Currency currency) {
        return currency == UgcUploadPayment.Currency.RedMeret ? StringCode.s_err_lack_merat_red : StringCode.s_err_lack_merat;
    }

    private UgcError UploadItem(GameSession session, IByteReader packet, UgcType ugcType) {
        long itemUid = packet.ReadLong();
        int itemId = packet.ReadInt();
        int amount = packet.ReadInt();
        string name = packet.ReadUnicodeString();
        packet.ReadByte();
        long cost = packet.ReadLong();
        bool useVoucher = packet.ReadBool();

        // The design window lists only the visible rows (UIUGCItemEditDialog, uiugcitemeditdialog.cpp:1234), so a
        // hidden row's item (the blueprint 35200000, which its own dialog makes) is never a new design from the client.
        if (!TableMetadata.UgcDesignTable.Entries.TryGetValue(itemId, out UgcDesignTable.Entry? ugcMetadata) || !ugcMetadata.Visible) {
            return UgcError.Refused;
        }

        // Only an item design goes to the outfit bag (furniture goes to the furnishing storage; a full bag
        // of another kind gets the item by mail).
        if (ugcType == UgcType.Item && session.Item.Inventory.FreeSlots(InventoryType.Outfit) <= 0) {
            return UgcError.s_err_inventory;
        }

        // The design window's text field holds UgcNameLengthMax characters, so a longer name is not the client's;
        // nothing is charged for it.
        ConstantsTable constants = session.ServerTableMetadata.ConstantsTable;
        if (!UgcRules.DesignNameValid(name, constants.UgcNameLengthMax)) {
            Logger.Warning("Refused design name of {Length} characters from {CharacterId}", name.Length, session.CharacterId);
            return UgcError.Refused;
        }

        // The voucher byte is the client's. Every path below either takes a coupon or the full price, or returns.
        // A running SaleUgcDesign event lowers the price as the design window shows it; of several, the highest
        // rate, as the client keeps it (gamerule.h:85).
        int saleRate = session.FindEvent(GameEventType.SaleUgcDesign)
            .Select(gameEvent => gameEvent.Metadata.Data is SaleUgcDesign sale ? sale.Rate : 0).DefaultIfEmpty(0).Max();
        long price = EventSaleRules.UgcDesignPrice(ugcMetadata.CreatePrice, saleRate);
        if (price < 0) {
            return UgcError.Refused;
        }
        Item? voucher = useVoucher
            ? session.Item.Inventory.Filter(item => item.Metadata.Property.Tag == ItemTag.FreeDesignCoupon && item.IsSpendable()).FirstOrDefault()
            : null;
        UgcUploadPayment.Currency currency = UgcUploadPayment.Of(ugcMetadata.CurrencyType);
        var paid = new UgcPendingFee(session.CharacterId, 0, MeretMarketCurrencyType.Meso, price, 0);
        long owned = currency switch {
            UgcUploadPayment.Currency.Meso => session.Currency.Meso,
            UgcUploadPayment.Currency.Meret => session.Currency.Meret,
            UgcUploadPayment.Currency.RedMeret => session.Currency.GameMeret,
            _ => MeretCost.Owned(MeretCost.Wallet.RedElseMeret, session.Currency.Meret, session.Currency.GameMeret, price),
        };
        switch (UgcUploadPayment.Decide(useVoucher, voucher != null, owned >= price)) {
            case UgcUploadPayment.Result.Voucher:
                // One coupon taken out as an item of its own (a whole stack of one leaves as it is), for a give-back
                // of that coupon: kept across packets, it must be no item the bag or a storage still holds.
                if (!session.Item.Inventory.TakeOff(voucher!.Uid, 1, out Item? taken)) {
                    session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_err_invalid_item));
                    return UgcError.Refused;
                }
                paid = paid with { VoucherItemId = voucher.Id, TakenVoucher = taken };
                break;
            case UgcUploadPayment.Result.Pay:
                // Each wallet is taken in one step. Another thread can take from it between the check and here
                // (a wedding hall paid by the partner): then answered as the lack branch does.
                if (currency == UgcUploadPayment.Currency.Meso) {
                    if (!session.Currency.TryTakeMeso(price)) {
                        return UgcError.s_err_lack_meso;
                    }
                    break;
                }
                MeretCost.Wallet wallet = currency switch {
                    UgcUploadPayment.Currency.Meret => MeretCost.Wallet.Meret,
                    UgcUploadPayment.Currency.RedMeret => MeretCost.Wallet.Red,
                    _ => MeretCost.Wallet.RedElseMeret,
                };
                // Counted as spent (use_merat) once the design is made (StoreFee).
                if (!session.Currency.TryTakeMerets(wallet, price, out bool red, notify: false)) {
                    session.Send(NoticePacket.MessageBox(LackText(currency)));
                    return UgcError.Refused;
                }
                if (red) {
                    session.Currency.NotifyGameMeretTaken(price, report: false);
                } else {
                    session.Currency.NotifyMeretTaken(price, report: false);
                }
                // The give-back returns the fee to the wallet that paid it.
                paid = paid with { Currency = red ? MeretMarketCurrencyType.RedMeret : MeretMarketCurrencyType.Meret };
                break;
            case UgcUploadPayment.Result.NoVoucher:
                session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_err_invalid_item));
                return UgcError.Refused;
            default:
                // Ugc 0 has a text for meso only; the meret texts stay a message box of their own.
                if (currency == UgcUploadPayment.Currency.Meso) {
                    return UgcError.s_err_lack_meso;
                }
                session.Send(NoticePacket.MessageBox(LackText(currency)));
                return UgcError.Refused;
        }

        Item? item = session.Field?.ItemDrop.CreateItem(itemId, ugcMetadata.ItemRarity);
        if (item == null) {
            GiveBack(session, paid);
            Logger.Fatal("Failed to create UGC item {ItemId}", itemId);
            throw new InvalidOperationException($"Fatal: Creating UGC item: {itemId}");
        }

        using WebStorage.Request request = WebStorage.Context();
        UgcResource? resource = request.CreateUgc(ugcType, session.CharacterId, itemId, DateTime.UtcNow + UgcRules.UploadWindow);
        if (resource == null) {
            GiveBack(session, paid);
            Logger.Fatal("Failed to create UGC resource for item {ItemUid}", item.Uid);
            throw new InvalidOperationException($"Fatal: Creating UGC resource: {item.Uid}");
        }

        item.Template = new UgcItemLook {
            Id = resource.Id,
            AccountId = session.AccountId,
            Author = session.PlayerName,
            CharacterId = session.CharacterId,
            CreationTime = DateTime.Now.ToEpochSeconds(),
            Name = name,
        };

        session.StagedUgcItem = item;
        session.UgcFees.Paid(paid with { UgcUid = resource.Id });
        session.Send(UgcPacket.Upload(resource));
        return UgcError.none;
    }

    private UgcError UploadBanner(GameSession session, IByteReader packet) {
        if (session.Field is null) return UgcError.Refused;
        long bannerId = packet.ReadLong();

        session.Field.Banners.TryGetValue(bannerId, out FieldUgcBanner? banner);
        if (banner is null) {
            Logger.Warning("Failed to find banner {BannerId}", bannerId);
            return UgcError.Refused;
        }

        BannerTable.Entry? bannerMetadata = TableMetadata.BannerTable.Entries.FirstOrDefault(x => x.Id == bannerId);
        if (bannerMetadata is null) {
            Logger.Warning("Failed to find banner metadata {BannerId}", bannerId);
            return UgcError.Refused;
        }

        List<BannerSlot> slots = [];
        List<(long SlotId, bool Found, bool Taken, int Hour)> asked = [];

        // Every slot is read and tested before any meret is taken: the hour priced is the reserved
        // slot's own, a slot is open only to the character that reserved it, and one refused slot
        // refuses the upload with nothing charged.
        byte hours = packet.ReadByte();
        for (int i = 0; i < hours; i++) {
            var reservation = packet.Read<UgcBannerReservation>();
            BannerSlot? bannerSlot = UgcRules.FindSavedBannerSlot(banner.SlotsSnapshot(), reservation.Uid);
            UgcItemLook? shown = bannerSlot?.Template;
            bool taken = bannerSlot == null || !UgcRules.BannerSlotOpenTo(bannerSlot.OwnerId, shown?.CharacterId ?? 0,
                !string.IsNullOrEmpty(shown?.Url), session.CharacterId);
            asked.Add((reservation.Uid, bannerSlot != null, taken, bannerSlot?.Hour ?? -1));
            if (bannerSlot != null) {
                slots.Add(bannerSlot);
            }
        }

        long fee = UgcRules.BannerUploadFee(bannerMetadata.Price, asked);
        if (fee < 0) {
            Logger.Warning("Refused banner upload {BannerId} from {CharacterId}", bannerId, session.CharacterId);
            return UgcError.Refused;
        }
        // Taken here without a packet (another thread can take merets too: a wedding hall paid by the partner),
        // shown once the resource is made, and given back when it is not.
        if (!session.Currency.TryTakeMeret(fee, notify: false)) {
            session.Send(NoticePacket.MessageBox(StringCode.s_err_lack_merat));
            return UgcError.Refused;
        }

        // The resource is made first, so a failure here takes nothing.
        using WebStorage.Request request = WebStorage.Context();
        UgcResource? resource = request.CreateUgc(UgcType.Banner, session.CharacterId, bannerId, DateTime.UtcNow + UgcRules.UploadWindow);
        if (resource == null) {
            session.Currency.ReturnMeret(fee);
            Logger.Fatal("Failed to create UGC resource for banner {BannerId}", bannerId);
            throw new InvalidOperationException($"Fatal: Creating UGC resource: {bannerId}");
        }
        // Counted as spent (use_merat) once the banner design is made (StoreFee).
        session.Currency.NotifyMeretTaken(fee, report: false);
        session.UgcFees.Paid(new UgcPendingFee(session.CharacterId, resource.Id, MeretMarketCurrencyType.Meret, fee, 0));

        UgcItemLook ugc = new() {
            Id = resource.Id,
            AccountId = session.AccountId,
            Author = session.PlayerName,
            CharacterId = session.CharacterId,
            CreationTime = DateTime.Now.ToEpochSeconds(),
            Name = $"AD Banner {bannerId}",
        };

        // The slots are the banner's own objects (found above), so the list itself does not change.
        lock (banner.Slots) {
            foreach (BannerSlot slot in slots) {
                slot.Template = ugc;
                slot.OwnerId = session.CharacterId;
            }
        }
        session.StagedBanner = banner;

        session.Send(UgcPacket.Upload(resource));
        return UgcError.none;
    }

    private UgcError UploadGuildBanner(GameSession session, IByteReader packet) {
        (long guildId, int bannerId) = UgcRules.ReadGuildPoster(packet);

        if (session.Guild.Guild is null) {
            Logger.Warning("Failed to find guild for UGC {GuildId}", guildId);
            return UgcError.Refused;
        }

        if (!UgcRules.OwnGuild(guildId, session.Guild.Id)) {
            Logger.Warning("Invalid guild for UGC {GuildId}", guildId);
            return UgcError.Refused;
        }

        // The client tests no rank right for a poster (CUgcManager::OpenGuildPosterUpload: a guild, and
        // the poster object of the guild house). The id is the object's housePosterId.
        if (!UgcRules.GuildPosterIdValid(bannerId, TableMetadata.InteractObjectTable.Entries.Values.Select(entry => entry.GuildPosterId))) {
            Logger.Warning("Invalid guild poster {PosterId} from {CharacterId}", bannerId, session.CharacterId);
            return UgcError.Refused;
        }

        using WebStorage.Request request = WebStorage.Context();
        UgcResource? resource = request.CreateUgc(UgcType.GuildBanner, session.CharacterId, session.Guild.Id, DateTime.UtcNow + UgcRules.UploadWindow);
        if (resource == null) {
            Logger.Fatal("Failed to create UGC resource for banner {BannerId}", bannerId);
            throw new InvalidOperationException($"Fatal: Creating UGC resource: {bannerId}");
        }

        session.StagedGuildPoster = new GuildPoster {
            Id = bannerId,
            OwnerId = session.CharacterId,
            OwnerName = session.PlayerName,
            ResourceId = resource.Id,
        };

        session.Send(UgcPacket.Upload(resource));
        return UgcError.none;
    }

    private UgcError UploadGuildEmblem(GameSession session, IByteReader packet) {
        long guildId = UgcRules.ReadGuildMark(packet);
        if (session.Guild.Guild is null) {
            Logger.Error("Cannot upload guild emblem without a guild");
            return UgcError.Refused;
        }

        if (!UgcRules.OwnGuild(guildId, session.Guild.Id)) {
            Logger.Warning("Invalid guild for UGC {GuildId}", guildId);
            return UgcError.Refused;
        }

        if (!session.Guild.HasPermission(session.CharacterId, GuildPermission.EditEmblem)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_no_authority));
            return UgcError.Refused;
        }

        using WebStorage.Request request = WebStorage.Context();
        UgcResource? resource = request.CreateUgc(UgcType.GuildEmblem, session.CharacterId, session.Guild.Id, DateTime.UtcNow + UgcRules.UploadWindow);
        if (resource == null) {
            Logger.Fatal("Failed to create UGC resource for guild id {GuildId}", session.Guild.Id);
            throw new InvalidOperationException($"Fatal: Creating UGC resource: {session.Guild.Id}");
        }

        session.StagedGuildEmblemUgc = resource.Id;
        session.Send(UgcPacket.Upload(resource));
        return UgcError.none;
    }

    private UgcError UploadLayoutBlueprint(GameSession session, IByteReader packet) {
        long blueprintUid = packet.ReadLong();
        long itemUid = packet.ReadLong();
        int itemId = packet.ReadInt();
        string name = packet.ReadUnicodeString();

        Item? item = session.StagedUgcItem;
        if (item is null || item.Uid != itemUid || item.Id != itemId) {
            Logger.Error("Failed to find staged item for UGC {ItemUid} {ItemId}", itemUid, itemId);
            return UgcError.Refused;
        }
        // The blueprint window's name field holds UgcNameLengthMax characters (UIItemBlueprintCreateDialog,
        // uiitemblueprintcreatedialog.cpp:5272-5275), as the design window's does: a longer name is not the client's.
        if (!UgcRules.DesignNameValid(name, session.ServerTableMetadata.ConstantsTable.UgcNameLengthMax)) {
            Logger.Debug("Refused blueprint name of {Length} characters from {CharacterId}", name.Length, session.CharacterId);
            return UgcError.Refused;
        }

        using WebStorage.Request request = WebStorage.Context();
        UgcResource? resource = request.CreateUgc(UgcType.LayoutBlueprint, session.CharacterId, itemId, DateTime.UtcNow + UgcRules.UploadWindow);
        if (resource == null) {
            Logger.Fatal("Failed to create UGC resource for layout blueprint for character {CharacterId}", session.CharacterId);
            throw new InvalidOperationException($"Fatal: Creating UGC resource for layout blueprint for character: {session.CharacterId}");
        }

        item.Template = new UgcItemLook {
            Id = resource.Id,
            AccountId = session.AccountId,
            Author = session.PlayerName,
            CharacterId = session.CharacterId,
            CreationTime = DateTime.Now.ToEpochSeconds(),
            Name = name,
        };

        session.StagedUgcItem = item;
        session.Send(UgcPacket.Upload(resource));
        return UgcError.none;
    }

    private void HandleConfirmation(GameSession session, IByteReader packet) {
        UgcUploadHeader info = UgcUploadHeader.Read(packet);
        long ugcUid = info.UgcUid;
        string ugcGuid = info.UgcName;

        if (info.AccountId != session.AccountId || info.CharacterId != session.CharacterId || ugcUid == 0) {
            Logger.Warning("Invalid UGC confirmation {AccountId} {CharacterId} {UgcUid}", info.AccountId, info.CharacterId, ugcUid);
            session.Send(UgcPacket.Error(info.Type, UgcError.Refused));
            return;
        }

        using WebStorage.Request webRequest = WebStorage.Context();
        UgcResource? resource = webRequest.GetUgc(ugcUid);
        if (resource == null) {
            Logger.Warning("Failed to find UGC resource {UgcUid}", ugcUid);
            session.Send(UgcPacket.Error(info.Type, UgcError.Refused));
            return;
        }

        // The client keeps its upload locked until the server answers its confirmation (CUgcManager::OnUgc): Ugc 4
        // (the stored path) finishes the upload, Ugc 0 drops it. Every confirmation sends one of the two.
        bool answered = false;
        void Answer() {
            answered = true;
            session.Send(UgcPacket.UpdatePath(resource));
        }

        // True for the upload that mode 1 charged; after it a mode 0 gives nothing back. A mode 3
        // whose kind is not the resource's finishes nothing, so its fee can still be given back.
        UgcPendingFee? paidFee = resource.Type == info.Type ? session.UgcFees.Finish(session.CharacterId, ugcUid) : null;
        bool paidUpload = paidFee != null;

        switch (info.Type) {
            case UgcType.Item or UgcType.Furniture or UgcType.Mount:
                ConfirmItem();
                break;
            case UgcType.Banner:
                ConfirmBanner();
                break;
            case UgcType.GuildBanner:
                ConfirmGuildBanner();
                break;
            case UgcType.GuildEmblem:
                ConfirmGuildEmblem();
                break;
            case UgcType.LayoutBlueprint:
                ConfirmLayoutBlueprint();
                break;
            default:
                Logger.Warning("Unhandled Confirmation for UGC Type {UgcType}", info.Type);
                break;
        }

        if (!answered) {
            session.Send(UgcPacket.Error(info.Type, UgcError.Refused));
        }

        session.StagedUgcItem = null;
        session.StagedGuildPoster = null;
        session.StagedGuildEmblemUgc = 0;
        return;

        void ConfirmGuildBanner() {
            Guild? guild = session.Guild.Guild;
            if (guild is null) {
                Logger.Warning("Failed to find guild for UGC {UgcUid}", ugcUid);
                return;
            }

            if (session.StagedGuildPoster is null || !UgcRules.GuildConfirmAllowed(session.StagedGuildPoster.ResourceId, ugcUid, resource.Type == UgcType.GuildBanner)) {
                Logger.Warning("Failed to find guild poster for UGC {UgcUid}", ugcUid);
                return;
            }

            try {
                var request = new GuildRequest {
                    RequestorId = session.CharacterId,
                    UpdatePoster = new GuildRequest.Types.UpdatePoster {
                        GuildId = session.Guild.Id,
                        Id = session.StagedGuildPoster.Id,
                        Picture = resource.Path,
                        OwnerId = session.StagedGuildPoster.OwnerId,
                        OwnerName = session.StagedGuildPoster.OwnerName,
                        ResourceId = session.StagedGuildPoster.ResourceId,
                    },
                };

                GuildResponse response = World.Guild(request);
                var error = (GuildError) response.Error;
                if (error != GuildError.none) {
                    session.Send(GuildPacket.Error(error));
                    return;
                }
                Answer();
            } catch (RpcException) { /* ignored */
            }
        }

        void ConfirmGuildEmblem() {
            Guild? guild = session.Guild.Guild;
            if (guild is null) {
                Logger.Warning("Failed to find guild for UGC {UgcUid}", ugcUid);
                return;
            }

            // Only the emblem upload this session started: any other resource id is not made the emblem.
            if (!UgcRules.GuildConfirmAllowed(session.StagedGuildEmblemUgc, ugcUid, resource.Type == UgcType.GuildEmblem)) {
                Logger.Warning("Failed to find guild emblem upload for UGC {UgcUid}", ugcUid);
                return;
            }

            try {
                var request = new GuildRequest {
                    RequestorId = session.CharacterId,
                    UpdateEmblem = new GuildRequest.Types.UpdateEmblem {
                        GuildId = session.Guild.Id,
                        Emblem = resource.Path,
                    },
                };

                GuildResponse response = World.Guild(request);
                var error = (GuildError) response.Error;
                if (error != GuildError.none) {
                    session.Send(GuildPacket.Error(error));
                    return;
                }
                Answer();
            } catch (RpcException) { /* ignored */
            }
        }

        void ConfirmBanner() {
            // Only the charged upload of this character: one that was given back shows nothing.
            if (!paidUpload) {
                Logger.Warning("Banner confirmation without a paid upload {UgcUid}", ugcUid);
                return;
            }
            // The banner the upload was staged on, also when the character has changed field since.
            UgcBanner? banner = session.StagedBanner;
            session.StagedBanner = null;
            List<BannerSlot> staged = banner?.SlotsSnapshot().Where(slot => slot.Template?.Id == ugcUid && slot.Template.CharacterId == session.CharacterId).ToList() ?? [];
            if (banner is null || staged.Count == 0) {
                // The fee was finished above and no banner shows the picture: it goes back. Before, it was lost.
                Logger.Warning("Failed to find banner for UGC {UgcUid}; its fee is given back", ugcUid);
                GiveBack(session, paidFee);
                return;
            }

            using (GameStorage.Request db = session.GameStorage.Context()) {
                foreach (BannerSlot slot in staged) {
                    slot.Template!.Url = resource.Path;
                    db.UpdateBannerSlot(slot);
                }
            }
            if (paidFee != null) {
                StoreFee(session, paidFee);
            }
            // A slot already live shows the picture now, to everyone on the banner's field; else the field kept the
            // default image until the hour ended (the live slot is sent only when it changes).
            if (banner is FieldUgcBanner live && staged.Any(slot => slot.Active)) {
                live.Show();
            }
            // banner (23100186 "Reserve an image registration on the billboard"): +1 per confirmed upload.
            session.ConditionUpdate(ConditionType.banner);

            // Shown now only on the banner's own field; elsewhere the banner list of that field has it.
            if (session.Field != null && session.Field.Banners.TryGetValue(banner.Id, out FieldUgcBanner? shown) && ReferenceEquals(shown, banner)) {
                session.Send(UgcPacket.UpdateBanner(banner));
            }
            Answer();
        }

        void ConfirmItem() {
            Item? item = session.StagedUgcItem;
            if (!paidUpload) {
                return;
            }
            // The fee of this upload is finished already: with no staged item of it (another upload's, or none) or
            // no design entry, nothing is made and the fee goes back. Before, it was lost.
            if (item?.Template == null || item.Template.Id != ugcUid || !TableMetadata.UgcDesignTable.Entries.TryGetValue(item.Id, out UgcDesignTable.Entry? ugcMetadata)) {
                Logger.Warning("UGC confirmation {UgcUid} of {CharacterId} has no staged design; its fee is given back", ugcUid, session.CharacterId);
                GiveBack(session, paidFee);
                return;
            }

            item.Template.Url = resource.Path;
            long uid;

            // Dont create the item if it's a furniture since it's tied to account id
            if (info.Type is UgcType.Furniture) {
                uid = session.Item.Furnishing.AddCube(item);
                if (uid == 0) {
                    // Furnishing storage did not take it (no free slot, or its write failed): the fee goes back.
                    Logger.Error("Failed to add UGC furnishing {ItemId} for {CharacterId}; its fee is given back", item.Id, session.CharacterId);
                    GiveBack(session, paidFee);
                    return;
                }
            } else {
                using GameStorage.Request db = session.GameStorage.Context();
                Item? newAdd = db.CreateItem(session.CharacterId, item);
                if (newAdd == null) {
                    // The fee was taken at the upload and the upload is finished: it goes back, as for a failed upload
                    // (Ugc 0). Before, it was lost. Chosen here: no answer is sent, as before.
                    Logger.Error("Failed to create UGC item {ItemId} for {CharacterId}; its fee is given back", item.Id, session.CharacterId);
                    GiveBack(session, paidFee);
                    return;
                }

                uid = newAdd.Uid;
                // The row is the character's already, so an item neither the bag nor the mail takes (a full bag and a
                // failed mail write) is not lost: it stays out of the bag, and the next login places or mails it.
                // Its result was not read before; it is logged now.
                if (!session.Item.AddOrMail(newAdd, notifyNew: true)) {
                    Logger.Error("UGC item {ItemUid} ({ItemId}) of {CharacterId} neither added nor mailed; its row stays the character's",
                        newAdd.Uid, newAdd.Id, session.CharacterId);
                }
            }

            StoreFee(session, paidFee!);
            session.Send(UgcPacket.UpdateItem(session.Player.ObjectId, uid, item, ugcMetadata.CreatePrice, info.Type));
            // A design made from a template counts with its kind (70400058 "Craft 1 template in the workshop":
            // codes 1 item, 2 furniture, 7 mount, the three kinds made here).
            session.ConditionUpdate(ConditionType.item_design, codeLong: (long) info.Type);
            Answer();
        }

        void ConfirmLayoutBlueprint() {
            Item? item = session.StagedUgcItem;
            if (item?.Template is null || item.Blueprint is null) {
                return;
            }
            // Only the preview this session staged on the blueprint: another resource id is not made its picture.
            if (!UgcRules.BlueprintConfirmAllowed(item.Template.Id, ugcUid, resource.Type == UgcType.LayoutBlueprint)) {
                Logger.Warning("Blueprint confirmation for another upload {UgcUid} from {CharacterId}", ugcUid, session.CharacterId);
                return;
            }

            item.Template.Url = resource.Path;

            using GameStorage.Request gameRequest = session.GameStorage.Context();
            if (!gameRequest.UpdateItem(item)) {
                Logger.Fatal("Failed to update UGC Item {ugcUid}", ugcUid);
                throw new InvalidOperationException($"Fatal: UGC Item update: {ugcUid}");
            }

            session.Send(UgcPacket.UpdateLayoutBlueprint(session.Player.ObjectId, item));
            Answer();
        }
    }

    private void HandleProfilePicture(GameSession session, IByteReader packet) {
        string path = packet.ReadUnicodeString();
        if (!UgcRules.ProfilePathValid(path, session.CharacterId)) {
            Logger.Warning("Refused profile picture path from {CharacterId}", session.CharacterId);
            return;
        }
        // Stored at once, not with the character's next save: the web server keeps the file of the stored path when
        // the next picture is uploaded (WebController.KeepCurrentProfile) and deletes the others. The session takes the
        // path only once it is stored, so its next save never names a file the web server may have deleted.
        using (GameStorage.Request db = session.GameStorage.Context()) {
            if (!db.SetCharacterPicture(session.CharacterId, session.AccountId, path, session.Player.Value.Character)) {
                Logger.Warning("Profile picture of {CharacterId} not stored", session.CharacterId);
                return;
            }
        }
        session.Player.Value.Character.Picture = path;

        session.ConditionUpdate(ConditionType.change_profile);
        session.Field?.Broadcast(UgcPacket.ProfilePicture(session.Player));
    }

    private static void HandleLoadBanners(GameSession session) {
        if (session.Field is null) return;
        session.Send(UgcPacket.LoadBanners(session.Field.Banners.Values.Select(fieldUgcBanner => (UgcBanner) fieldUgcBanner).ToList()));
    }

    private void HandleReserveBanner(GameSession session, IByteReader packet) {
        if (session.Field is null) return;
        long bannerId = packet.ReadLong();
        int hours = packet.ReadInt();

        if (hours is <= 0 or > 24) {
            return;
        }

        session.Field.Banners.TryGetValue(bannerId, out FieldUgcBanner? banner);
        if (banner is null) {
            Logger.Warning("Failed to find banner {BannerId}", bannerId);
            return;
        }

        var asked = new List<(int Date, int Hour)>(hours);
        for (int i = 0; i < hours; i++) {
            var reservation = packet.Read<UgcBannerReservation>();
            asked.Add((reservation.Date, reservation.Hour));
        }

        // Reserving is free, so it is bounded: the slots this character holds on the field without
        // a finished design, and the ones of this request, stay within UgcRules.BannerReserveMax.
        int room = UgcRules.BannerReserveRoom(session.Field.Banners.Values.Sum(other =>
            other.SlotsSnapshot().Count(slot => UgcRules.BannerSlotHeld(slot.OwnerId, !string.IsNullOrEmpty(slot.Template?.Url), slot.Expired, session.CharacterId))));

        // The hours are tested and taken under the list's lock, so two sessions asking for the same
        // hour get it once. The rows are written after the lock: the field thread takes the same lock
        // in its update and must not wait for the database.
        List<BannerSlot> newSlots = UgcRules.ReserveBannerSlots(banner.Slots, banner.Id, asked, session.CharacterId, room, DateTimeOffset.UtcNow,
            TimeZoneInfo.Local, out List<BannerSlot> created, out List<BannerSlot> claimed);
        // The new rows in one write: a failed write takes the whole request back.
        bool added = UgcRules.SaveReservedSlots(banner.Slots, newSlots, created, claimed, slots => {
            using GameStorage.Request db = session.GameStorage.Context();
            db.AddBannerSlots(slots);
        }, ex => Logger.Error(ex, "Failed to save banner slots {BannerId} {Hours}", bannerId, string.Join(",", created.Select(slot => $"{slot.Date}:{slot.Hour}"))));

        session.Send(UgcPacket.ReserveBannerSlots(bannerId, newSlots));
        // The banner's hours as they are now (mode 8, CUgcManager::OnReserveBannerList): the client shows an hour as
        // taken only from this list, so without it an hour reserved after the field was entered (by anyone, the asker
        // too) still showed free, and asking for it failed with code 43. When new hours were taken everyone on the
        // field gets it; else only the asker, whose list was out of date or who asked again for its own hours.
        if (added) {
            session.Field.Broadcast(UgcPacket.UpdateBanner(banner));
        } else {
            session.Send(UgcPacket.UpdateBanner(banner));
        }
    }
}
