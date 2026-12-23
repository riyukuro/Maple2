using System.Collections.Concurrent;
using System.Numerics;
using Grpc.Core;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Game.Pvp;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using static Maple2.Model.Error.CharacterCreateError;

namespace Maple2.Server.Game.PacketHandlers;

public class ItemUseHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.RequestItemUse;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required GameStorage GameStorage { private get; init; }
    public required TableMetadataStorage TableMetadata { private get; init; }
    public required BanWordStorage BanWordStorage { private get; init; }
    // ReSharper restore All
    #endregion

    // The checks an item use passes before its function runs: not expired (pets and maid furnishings excepted), a
    // PC bang item only at a PC bang, a premium-club item only with premium club, a wedding item only while married,
    // not an item (or a socketed gem) bound to another character, a shadow world item only in the shadow world.
    // RequestItemBox runs them too (ItemBoxHandler). A locked item is used like any other: the
    // client's UseItem (@0x140d1bd60) does not ask the item lock, which (CItemLockManager::CanUseItem) guards only
    // the trade, the black market, the shop sell, the drop/destroy and the dismantle.
    public static bool UseAllowed(GameSession session, Item item) {
        if (!ItemLockRules.ExpiryAllowsUse(item.IsExpired(), item.Metadata.Property.Type, MaidRules.MaidId(item.Metadata, false))) {
            return false;
        }
        // The item's requirements (Unk_Inventory::GetItemRequirementError @0x140a65860): a PC bang item only at a PC bang
        // (error 6, asked first), its gender, its job and its level.
        Character character = session.Player.Value.Character;
        ItemMetadataLimit limit = item.Metadata.Limit;
        if (limit.RequirePcBang && session.PcBang.Grade <= 0) {
            return false;
        }
        if (limit.Gender != Gender.All && limit.Gender != character.Gender) {
            return false;
        }
        if (!JobAllowed(limit, character.Job.Code())) {
            return false;
        }
        if (limit.Level > character.Level) {
            return false;
        }
        if (limit.RequireVip && session.Player.Value.Account.PremiumTime < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) {
            return false;
        }
        // A wedding item only while married, also with a divorce filed (WeddingManager::IsInProgress); the client
        // answers its error 7 and sends nothing.
        if (limit.RequireWedding && !MarriageManager.InProgress(session.Marriage.Marriage.Status)) {
            return false;
        }
        // The owner bind (FUN_1406343b0, the last check of the client's CanUseItem @0x140d1b610, notice 0xfe): an item
        // bound to another character, or one with a gem in its sockets bound to another character, is not used.
        if (FittingDollRules.BindingOwner(item, session.CharacterId).CharacterId != 0) {
            return false;
        }
        return item.Metadata.Function?.OnlyShadowWorld != true || session.Field?.Metadata.Property.Continent == Continent.ShadowWorld;
    }

    // Unk_Inventory::RequestUseItem (@0x140a61db0), the client's only sender of the item use: a dead player sends none
    // (it shows its own text), only an item box of these three functions is opened while dead.
    public static bool DeadMayUse(ItemFunction? function) =>
        function is ItemFunction.OpenItemBox or ItemFunction.OpenItemBoxLullu or ItemFunction.OpenItemBoxLulluSimple;

    // ItemLimit::IsJobAllowed (@0x140545c80, itemdatastruct.cpp:690): no job is allowed nothing, a job in
    // disableJobLimit is refused (tested before a beginner counts as a knight: KR's 7 items with the list name the
    // beginner), then a beginner counts as a knight, and a limit list that is empty or names job 0 or the beginner
    // allows every job.
    public static bool JobAllowed(ItemMetadataLimit limit, JobCode job) {
        if (job == JobCode.None || limit.DisableJobLimits?.Contains(job) == true) {
            return false;
        }
        if (job == JobCode.Newbie) {
            job = JobCode.Knight;
        }
        JobCode[] limits = limit.JobLimits;
        return limits.Length == 0 || limits.Any(entry => entry is JobCode.None or JobCode.Newbie || entry == job);
    }

    public override void Handle(GameSession session, IByteReader packet) {
        if (session.Field is null) return;
        long itemUid = packet.ReadLong();

        Item? item = session.Item.Inventory.Get(itemUid);
        if (item == null) {
            Logger.Warning("RequestItemUse for invalid item:{ItemUid}", itemUid);
            return;
        }

        if (session.Player.IsDead && !DeadMayUse(item.Metadata.Function?.Type)) {
            return;
        }
        if (!UseAllowed(session, item)) {
            return;
        }
        // An item use while stunned is logged, and refused only with the switch on (PlayerControlRules).
        if (PlayerControlRules.Stunned(session.Player, "RequestItemUse", item.Id)) {
            return;
        }
        if (DesignLabRules.RefusedItemUse(item.Metadata.Function?.Type) && DesignLabRules.RefusesTransfer(session)) {
            // The windows that wait for the use's answer get the one their own refusals get: the box answer (the Lullu
            // and limited boxes), the gacha and pet box results with nothing in them (as an open that gave nothing,
            // ItemBoxManager) and the treasure map's failure (its dialog goes back to its list).
            switch (item.Metadata.Function?.Type) {
                case ItemFunction.OpenItemBoxLullu or ItemFunction.OpenItemBoxLulluSimple or ItemFunction.OpenItemBoxLimitedQuantity:
                    session.Send(ItemBoxPacket.Open(item.Id, 0, ItemBoxError.s_err_cannot_open_multi_itembox_inventory_fail));
                    break;
                case ItemFunction.OpenGachaBox:
                    session.Send(ItemScriptPacket.Gacha(Array.Empty<Item>()));
                    break;
                case ItemFunction.OpenPetBox:
                    session.Send(ItemScriptPacket.PetBox(Array.Empty<(Item Item, bool Special)>()));
                    break;
                case ItemFunction.TreasureMap:
                    session.Send(ItemScriptPacket.TreasureMapFailed());
                    break;
            }
            return;
        }

        switch (item.Metadata.Function?.Type) {
            case ItemFunction.OpenUGCEvent:
                // The OX quiz host ticket: the create dialog of the home OX quiz event (HomeActionHandler).
                HomeActionHandler.OpenUgcOx(session);
                break;
            case ItemFunction.BlueprintImport:
                HandleBlueprintImport(session, item);
                break;
            case ItemFunction.StoryBook:
                HandleStoryBook(session, item);
                break;
            case ItemFunction.ChatEmoticonAdd:
                HandleChatSticker(session, item);
                break;
            case ItemFunction.EnchantScroll:
                HandleEnchantScroll(session, item);
                break;
            case ItemFunction.ItemRemakeScroll:
                HandleItemRemakeScroll(session, item);
                break;
            case ItemFunction.ItemSocketScroll:
                HandleItemSocketScroll(session, item);
                break;
            case ItemFunction.TitleScroll:
                HandleTitleScroll(session, item);
                break;
            case ItemFunction.OpenCoupleEffectBox:
                HandleBuddyBadgeBox(session, packet, item);
                break;
            case ItemFunction.ExpendCharacterSlot:
                HandleExpandCharacterSlot(session, item);
                break;
            case ItemFunction.ChangeCharName:
                HandleChangeCharacterName(session, packet, item);
                break;
            case ItemFunction.ChangeGender:
                HandleChangeGender(session, item);
                break;
            case ItemFunction.VIPCoupon:
                HandlePremiumClubCoupon(session, item);
                break;
            case ItemFunction.SelectItemBox:
                HandleSelectItemBox(session, packet, item);
                break;
            case ItemFunction.OpenItemBox:
            case ItemFunction.OpenItemBoxWithKey:
                HandleOpenItemBox(session, item);
                break;
            case ItemFunction.OpenGachaBox:
                HandleOpenGacha(session, packet, item);
                break;
            case ItemFunction.OpenItemBoxLullu:
                HandleOpenItemBoxLullu(session, packet, item);
                break;
            case ItemFunction.OpenItemBoxLulluSimple:
                HandleOpenItemBoxLulluSimple(session, packet, item);
                break;
            case ItemFunction.ItemRePackingScroll:
                HandleItemRepackingScroll(session, item);
                break;
            case ItemFunction.ItemChangeBeauty:
                HandleItemChangeBeauty(session, item);
                break;
            case ItemFunction.InstallBillBoard:
                HandleInstallBillBoard(session, packet, item);
                break;
            case ItemFunction.OpenMassive:
                HandleOpenMassive(session, packet, item);
                break;
            case ItemFunction.DefenseGuard:
                HandleDefenseGuard(session, item);
                break;
            case ItemFunction.LevelPotion:
                HandleLevelPotion(session, item);
                break;
            case ItemFunction.SurvivalLevelExp:
                HandleSurvivalLevelExp(session, item);
                break;
            case ItemFunction.SurvivalScan:
                HandleSurvivalScan(session, item);
                break;
            case ItemFunction.SurvivalSkin:
                // A medal row in the bag: learned with the item used, in one transaction (SurvivalManager.UseMedal).
                session.Survival.UseMedal(item);
                break;
            case ItemFunction.CreateReactor:
                HandleCreateReactor(session, item);
                break;
            case ItemFunction.FestivalEvent:
                HandleFestivalEvent(session, item);
                break;
            case ItemFunction.WeddingExpItem:
                HandleWeddingExpItem(session, item);
                break;
            case ItemFunction.HongBao:
                HandleHongBao(session, item);
                break;
            case ItemFunction.AddAdditionalEffect:
                HandleAddAdditionalEffect(session, item);
                break;
            case ItemFunction.ExpandInven:
                HandleExpandInventory(session, item);
                break;
            case ItemFunction.QuestScroll:
                HandleQuestScroll(session, item);
                break;
            case ItemFunction.RecallParty:
                HandleRecallParty(session, item);
                break;
            case ItemFunction.RecallGuild:
                if (!CashCallCooling(session, item)) {
                    HandleRecallGuild(session, item);
                }
                break;
            case ItemFunction.RecallWedding:
                if (!CashCallCooling(session, item)) {
                    HandleRecallWedding(session, item);
                }
                break;
            case ItemFunction.CallAirTaxi:
                HandleCallAirTaxi(session, packet, item);
                break;
            case ItemFunction.ItemActiveCodiTab:
                HandleItemActiveCodiTab(session, item);
                break;
            case ItemFunction.OpenItemBoxLimitedQuantity:
                HandleOpenItemBoxLimitedQuantity(session, item);
                break;
            case ItemFunction.OpenPetBox:
                HandleOpenPetBox(session, packet, item);
                break;
            case ItemFunction.QuestStart:
                HandleQuestStart(session, item);
                break;
            case ItemFunction.TreasureMap:
                HandleTreasureMap(session, packet, item);
                break;
            case ItemFunction.OpenBank:
                if (!CashCallCooling(session, item)) {
                    HandleOpenBank(session, item);
                }
                break;
            case ItemFunction.OpenInstrument:
                // The client plays the instrument itself: its OpenInstrument use (0x140d23c50) enters the play
                // state, which opens the play dialog, and only then sends this use, with no reply read. The
                // server takes the instrument from PlayInstrument (InstrumentHandler), which checks the item.
                break;
            case ItemFunction.CallBlackMarket:
                if (!CashCallCooling(session, item)) {
                    HandleCallBlackMarket(session, item);
                }
                break;
            case ItemFunction.CallMedic:
                HandleCallMedic(session, item);
                break;
            case ItemFunction.OpenDungeonItemBox:
                HandleOpenDungeonItemBox(session, item);
                break;
            case ItemFunction.PetTraining:
                HandlePetTraining(session, item, packet);
                break;
            case ItemFunction.AddPetEXP:
                HandleAddPetExp(session, item);
                break;
            case ItemFunction.UGCMapPackage:
                HandleUgcMapPackage(session, item, packet);
                break;
            case ItemFunction.ResetAbilityCoolTime:
                HandleResetAbilityCoolTime(session, item);
                break;
            case ItemFunction.ChangeGuildName:
                HandleChangeGuildName(session, item, packet);
                break;
            case ItemFunction.PetExtraction:
                HandlePetExtraction(session, item, packet);
                break;
            case ItemFunction.CashAttendEvent:
                HandleCashAttendEvent(session, item);
                break;
            default:
                Logger.Warning("Unhandled item function: {Name}", item.Metadata.Function?.Type);
                return;
        }
    }

    private void HandleBlueprintImport(GameSession session, Item item) {
        if (item.Blueprint is null) {
            Logger.Error("Item {ItemUid} is missing blueprint", item.Uid);
            return;
        }

        Plot? plot = session.Housing.GetIndoorPlot();
        if (plot is null) {
            session.Send(NoticePacket.Message(StringCode.s_ugcmap_not_use_blueprint_item, NoticePacket.Flags.Message | NoticePacket.Flags.Alert));
            return;
        }

        if (plot.Cubes.Count != 0) {
            session.Send(NoticePacket.Message(StringCode.s_err_ugcmap_package_clear_indoor_first, NoticePacket.Flags.Message | NoticePacket.Flags.Alert));
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        HomeLayout? layout = db.GetHomeLayout(item.Blueprint.BlueprintUid);
        if (layout == null) {
            return;
        }

        if (!session.Housing.RequestLayout(layout, out (Dictionary<FurnishingCurrencyType, long> cubeCosts, int cubeCount) result)) {
            return;
        }

        session.Housing.StagedItemBlueprint = item.Blueprint;
        session.Housing.StagedBlueprintItemUid = item.Uid;
        // The client has a blueprint bill pending for this item (FUN_140ee8610, uiugccubebilldialog.cpp:181) and
        // confirms it with RequestCube 70. The bill is not a preview, so the confirm is sent.
        session.Send(CubePacket.CalculateEstimate(result.cubeCosts, result.cubeCount, preview: false));
    }

    // An interior package (UgcMapPackageRules): the text is "false" or "true". The client's checks are made again, with
    // its messages: the owner's indoor home, a package the server has, and for "false" a home of the package's size
    // with no cubes. Storage room is checked, then the package is used up and built (HousingManager.InstallPackage).
    private static void HandleUgcMapPackage(GameSession session, Item item, IByteReader packet) {
        if (UgcMapPackageRules.Confirmed(packet.ReadUnicodeString()) is not { } confirmed) {
            return;
        }
        void Refuse(StringCode code) => session.Send(NoticePacket.Message(code, NoticePacket.Flags.Message | NoticePacket.Flags.Alert));

        if (session.Field is not HomeFieldManager home || session.Field.MapId != session.Player.Value.Home.Indoor.MapId) {
            Refuse(StringCode.s_err_ugcmap_package_should_use_in_indoor);
            return;
        }
        if (home.OwnerId != session.AccountId) {
            Refuse(StringCode.s_err_ugcmap_package_cant_use_in_others_home);
            return;
        }
        Plot? plot = session.Housing.GetIndoorPlot();
        if (plot is null || plot.IsPlanner) {
            Refuse(StringCode.s_err_ugcmap_package_not_a_valid_indoor);
            return;
        }
        string name = item.Metadata.Function?.Parameters.Trim() ?? "";
        if (name.Length == 0 || !session.MapMetadata.TryGetExportedUgc(name, out ExportedUgcMapMetadata? package)) {
            Refuse(StringCode.s_err_ugcmap_package_not_a_valid_package_item);
            return;
        }
        Home owner = session.Player.Value.Home;
        if (UgcMapPackageRules.Refusal(confirmed, owner.Area, owner.Height, plot.Cubes.Count, UgcMapPackageRules.Size(package)) is { } refusal) {
            Refuse(refusal);
            return;
        }
        if (session.Housing.InstallPackage(plot, package, () => session.Item.Inventory.Consume(item.Uid, 1), out _) is { } failed) {
            Refuse(failed);
            return;
        }
        // The package's cubes are stored as they are placed, so the used package is stored too (outside the plot's
        // edit lock, which a store must not be taken under): left to the session save, a crash gave it back next to
        // the built home.
        StoreBag(session, "home package", item);
    }

    private static void HandleStoryBook(GameSession session, Item item) {
        if (!int.TryParse(item.Metadata.Function?.Parameters, out int storyBookId)) {
            return;
        }

        session.ConditionUpdate(ConditionType.openStoryBook, codeLong: storyBookId);
        session.Send(StoryBookPacket.Load(storyBookId));
    }

    private static void HandleChatSticker(GameSession session, Item item) {
        Dictionary<string, string> parameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);

        if (!parameters.ContainsKey("id") || !int.TryParse(parameters["id"], out int stickerSetId)) {
            session.Send(ChatStickerPacket.Error(ChatStickerError.s_msg_chat_emoticon_add_failed));
            return;
        }

        int duration = 0;
        if (parameters.TryGetValue("durationSec", out string? durationString)) {
            int.TryParse(durationString, out duration);
        }

        long? held = session.Player.Value.Unlock.StickerSets.TryGetValue(stickerSetId, out long set) ? set : null;
        long? newTime = ChatStickerRules.NewExpiry(held, duration, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (newTime == null) {
            session.Send(ChatStickerPacket.Error(ChatStickerError.s_msg_chat_emoticon_add_failed_already_exist));
            return;
        }

        IDictionary<int, long> sets = session.Player.Value.Unlock.StickerSets;
        if (!StoredGift.UseForCharacter(session, item, set: () => sets[stickerSetId] = newTime.Value, unset: () => {
                if (held != null) {
                    sets[stickerSetId] = held.Value;
                } else {
                    sets.Remove(stickerSetId);
                }
            })) {
            session.Send(ChatStickerPacket.Error(ChatStickerError.s_msg_chat_emoticon_add_failed));
            return;
        }

        session.Send(ChatStickerPacket.Add(item, new ChatSticker(stickerSetId, newTime.Value)));
    }

    private void HandleEnchantScroll(GameSession session, Item item) {
        if (!int.TryParse(item.Metadata.Function?.Parameters, out int enchantId)) {
            session.Send(EnchantScrollPacket.Error(EnchantScrollError.s_enchantscroll_invalid_scroll));
            return;
        }

        if (!TableMetadata.EnchantScrollTable.Entries.TryGetValue(enchantId, out EnchantScrollMetadata? metadata)) {
            session.Send(EnchantScrollPacket.Error(EnchantScrollError.s_enchantscroll_invalid_scroll));
            return;
        }

        session.Send(EnchantScrollPacket.UseScroll(item, metadata));
    }

    private static void HandleItemRemakeScroll(GameSession session, Item item) {
        session.Send(ChangeAttributesScrollPacket.UseScroll(item));
    }

    private void HandleItemSocketScroll(GameSession session, Item item) {
        if (!int.TryParse(item.Metadata.Function?.Parameters, out int scrollId)) {
            session.Send(ItemSocketScrollPacket.Error(ItemSocketScrollError.s_itemsocket_scroll_error_server_default));
            return;
        }

        if (!TableMetadata.ItemSocketScrollTable.Entries.TryGetValue(scrollId, out ItemSocketScrollMetadata? metadata)) {
            session.Send(ItemSocketScrollPacket.Error(ItemSocketScrollError.s_itemsocket_scroll_error_server_default));
            return;
        }

        session.Send(ItemSocketScrollPacket.UseScroll(item, metadata));
    }

    private static void HandleTitleScroll(GameSession session, Item item) {
        if (!int.TryParse(item.Metadata.Function?.Parameters, out int titleId)) {
            return;
        }

        if (session.Player.Value.Unlock.HasTitle(titleId)) {
            session.Send(ChatPacket.Alert(StringCode.s_title_scroll_duplicate_err));
            return;
        }

        Unlock unlock = session.Player.Value.Unlock;
        if (!StoredGift.UseForCharacter(session, item, set: () => unlock.AddTitle(titleId), unset: () => unlock.RemoveTitle(titleId))) {
            StoredGift.SendNotStored(session, item);
            return;
        }
        session.Send(UserEnvPacket.AddTitle(titleId));
    }

    private void HandleBuddyBadgeBox(GameSession session, IByteReader packet, Item item) {
        string targetUser = packet.ReadUnicodeString();

        if (targetUser == session.PlayerName) {
            session.Send(NoticePacket.MessageBox(StringCode.s_couple_effect_error_openbox_myself_char));
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        long characterId = db.GetCharacterId(targetUser);
        if (!session.PlayerInfo.GetOrFetch(characterId, out PlayerInfo? receiverInfo)) {
            session.Send(NoticePacket.MessageBox((StringCode.s_couple_effect_error_openbox_charname)));
            return;
        }

        if (receiverInfo.AccountId == session.Player.Value.Character.AccountId) {
            session.Send(NoticePacket.MessageBox(StringCode.s_couple_effect_error_openbox_myself_account));
            return;
        }

        int[] buddyBadgeBoxParams = item.Metadata.Function?.Parameters.Split(',').Select(int.Parse).ToArray() ?? [];
        if (buddyBadgeBoxParams.Length != 2) {
            session.Send(NoticePacket.MessageBox(StringCode.s_couple_effect_error_openbox_unknown));
            Logger.Error("Invalid buddy badge box parameters: {Parameters}", item.Metadata.Function?.Parameters);
            return;
        }

        Item? selfBadge = session.Field?.ItemDrop.CreateItem(buddyBadgeBoxParams[0], buddyBadgeBoxParams[1]);
        if (selfBadge == null) {
            session.Send(NoticePacket.MessageBox(StringCode.s_couple_effect_error_openbox_unknown));
            Logger.Error("Failed to create buddy badge box item: {Parameters}", buddyBadgeBoxParams[0]);
            return;
        }
        selfBadge.CoupleInfo = new ItemCoupleInfo(receiverInfo.CharacterId, receiverInfo.Name, true);

        if (!session.Item.Inventory.CanAdd(selfBadge)) {
            session.Send(NoticePacket.MessageBox(StringCode.s_gem_error_inventory_full));
            return;
        }

        Item? receiverItem = session.Field?.ItemDrop.CreateItem(buddyBadgeBoxParams[0], buddyBadgeBoxParams[1]);
        if (receiverItem == null) {
            session.Send(NoticePacket.MessageBox(StringCode.s_couple_effect_error_openbox_unknown));
            Logger.Error("Failed to create buddy badge box item: {Parameters}", buddyBadgeBoxParams[0]);
            return;
        }
        receiverItem.CoupleInfo = new ItemCoupleInfo(session.Player.Value.Character.Id, session.PlayerName);

        var receiverMail = new Mail() {
            ReceiverId = receiverInfo.CharacterId,
            Type = MailType.System,
            ContentArgs = [
                ("str", $"{session.PlayerName}"),
            ],
        };

        receiverMail.SetTitle(StringCode.s_couple_effect_mail_title_receiver);
        receiverMail.SetContent(StringCode.s_couple_effect_mail_content_receiver);
        receiverMail.SetSenderName(StringCode.s_couple_effect_mail_sender);

        // Both badges, the partner's mail and the taken box are stored in one transaction, together or not at all; the
        // box leaves the bag in memory after the commit. Before, the opener's badge was written after the commit, so a
        // failed write or a crash in between lost it with the box used.
        Mail? sentMail = null;
        StoredGift? gift = StoredGift.Store(session, [selfBadge], [(item.Uid, 1)], alsoSave: purchase => {
            sentMail = purchase.CreateMail(receiverMail);
            return sentMail != null && purchase.CreateItem(sentMail.Id, receiverItem) != null;
        });
        if (gift == null || sentMail == null) {
            // A box that left the bag between its save and the commit is kept where it went: the partner's mail is
            // committed then, and is deleted as the opener's badge is taken back. After a rollback this finds nothing.
            // A store whose end is unknown may have kept everything, so its mail stays.
            if (sentMail != null && !session.StoreEndUnknown) {
                db.DeleteMail(sentMail.Id, receiverInfo.CharacterId);
            }
            session.Send(NoticePacket.MessageBox(StringCode.s_couple_effect_error_openbox_unknown));
            Logger.Error("Failed to send buddy badge {ItemId} to character id: {CharacterId}", buddyBadgeBoxParams[0], receiverInfo.CharacterId);
            return;
        }

        try {
            session.World.NotifyMail(receiverInfo.CharacterId, sentMail.Id);
        } catch { /* ignored */
        }

        gift.Hand();
        session.Send(NoticePacket.MessageBox(new InterfaceText(StringCode.s_couple_effect_mail_send_partner, receiverInfo.Name)));
    }

    private static void HandleExpandCharacterSlot(GameSession session, Item item) {
        if (session.Player.Value.Account.MaxCharacters >= Constant.ServerMaxCharacters) {
            session.Send(ItemUsePacket.MaxCharacterSlots());
            return;
        }

        Account account = session.Player.Value.Account;
        if (!StoredGift.UseForCharacter(session, item, set: () => account.MaxCharacters++, unset: () => account.MaxCharacters--)) {
            StoredGift.SendNotStored(session, item);
            return;
        }
        session.Send(ItemUsePacket.CharacterSlotAdded());
    }

    // The gender voucher. KMS2: the voucher leaves the bag, hair, face, face decoration and ear
    // come off (ItemPutOff), a Notice 5 message box closes the game scene, and the character list
    // then shows the other gender with new items in those slots. The client shows the notice's text
    // as it is (CSceneStateGame::OnNotice, kind 5), so it has to be the done text,
    // s_change_gender_result_success (756 in this client). The KMS2 notice carried id 755 on build
    // 2521; in this client's table 755 is the worn-items refusal, which showed after a change that
    // went through.
    private void HandleChangeGender(GameSession session, Item item) {
        Character character = session.Player.Value.Character;
        Gender gender = GenderChangeRules.Other(character.Gender);

        var picks = new List<(EquipSlot Slot, ItemMetadata Metadata)>();
        foreach (EquipSlot slot in GenderChangeRules.LookSlots) {
            if (!TableMetadata.DefaultItemsTable.Common.TryGetValue(slot, out int[]? ids)) {
                continue;
            }
            var defaults = new List<(int Id, Gender Limit)>();
            foreach (int defaultId in ids) {
                if (session.ItemMetadata.TryGet(defaultId, out ItemMetadata? metadata)) {
                    defaults.Add((defaultId, metadata.Limit.Gender));
                }
            }
            if (session.ItemMetadata.TryGet(GenderChangeRules.PickDefault(defaults, gender), out ItemMetadata? pick)) {
                picks.Add((slot, pick));
            }
        }

        List<Item>? looks;
        lock (session.Item) {
            // The client refuses both by itself: the wedding state with its own text, the worn items with this one.
            // It asks the wedding state only while the Wedding feature is on (ChangeGender @0x140d22dd0, id 0x104).
            if (session.ServerTableMetadata.FeatureTable.IsOn(WeddingHandler.Feature)
                && !GenderChangeRules.WeddingAllows(session.Marriage.Marriage.Status)) {
                session.Send(NoticePacket.MessageBox(StringCode.s_change_gender_result_failed));
                return;
            }
            foreach (ConcurrentDictionary<EquipSlot, Item> tab in new[] { session.Item.Equips.Gear, session.Item.Equips.Outfit, session.Item.Equips.Outfit2 }) {
                foreach ((EquipSlot slot, Item gear) in tab) {
                    if (GenderChangeRules.BlocksChange(slot, gear.Metadata.Limit.Gender)) {
                        session.Send(NoticePacket.MessageBox(StringCode.s_change_gender_err_equip_items));
                        return;
                    }
                }
            }

            looks = GenderChangeRules.NewLooks(session.Item.Equips.Outfit, picks);
        }

        // The voucher, the gender, the new look's rows and the old look's leaving are one store (StoredGift). Before,
        // the new rows were written first, on their own: a stop then left them worn next to the old look.
        bool flipped = false;
        var worn = new List<Item>();
        var replaced = new List<Item>();
        if (looks == null || !StoredGift.Give(session, [], [(item.Uid, 1)], alsoSave: db => {
                foreach (Item look in looks) {
                    Item? created = db.CreateItem(session.CharacterId, look);
                    if (created == null) {
                        return false;
                    }
                    worn.Add(created);
                }
                replaced.AddRange(looks.Select(look => session.Item.Equips.Outfit.GetValueOrDefault((EquipSlot) look.Slot)).OfType<Item>());
                if (replaced.Count > 0 && !db.SaveItems(0, replaced.ToArray())) {
                    return false;
                }
                flipped = true;
                character.Gender = gender;
                return db.SavePlayer(session.Player);
            }, afterCommit: () => {
                lock (session.Item) {
                    GenderChangeRules.Wear(session.Item.Equips.Outfit, worn, takeOff: old => {
                        // As an unequip of a look item: discarded, never back to the bag.
                        old.Group = ItemGroup.Default;
                        old.Slot = -1;
                        session.Item.Inventory.Discard(old);
                        session.Field?.Broadcast(EquipPacket.UnequipItem(session.Player, old));
                        session.Buffs.RemoveItemBuffs(old);
                    });
                }
            }, undo: () => {
                if (flipped) {
                    character.Gender = GenderChangeRules.Other(gender);
                }
            }, writeBack: db => (worn.Count == 0 || db.SaveItems(0, worn.ToArray()))
                && (replaced.Count == 0 || db.SaveItems(session.CharacterId, replaced.ToArray())) && db.SavePlayer(session.Player))) {
            session.Send(NoticePacket.MessageBox(StringCode.s_change_gender_result_failed));
            return;
        }

        session.Send(NoticePacket.Disconnect(StringCode.s_change_gender_result_success));
    }

    private void HandleChangeCharacterName(GameSession session, IByteReader packet, Item item) {
        string newName = packet.ReadUnicodeString();

        // The same checks as the name check before the confirm box. The game scene reads no
        // CharacterCreate packet, so a refusal is a message box with the client's name change text.
        int width = NameValidator.CharacterNameWidth(newName, Target.LOCALE);
        bool blank = CharacterCreateRules.IsBlankName(newName);
        bool banned = !blank && BanWordStorage.ContainsBannedWord(newName, BanTextChecks.CharacterName);
        using GameStorage.Request db = GameStorage.Context();
        bool taken = !blank && db.GetCharacterId(newName) != default;
        NameChangeRules.Refusal refusal = NameChangeRules.Check(blank, width, Constant.CharacterNameLengthMin, Constant.CharacterNameLengthMax, banned, taken);
        if (refusal != NameChangeRules.Refusal.None) {
            (StringCode code, string[] args) = NameChangeRules.Text(refusal, newName);
            session.Send(NoticePacket.MessageBox(new InterfaceText(code, args)));
            return;
        }

        // The name is written at once: the name's unique index decides between this rename and a create or another
        // rename with the same name, and the voucher is used up only for a name that was written.
        // The voucher is used in the same transaction, so neither is stored without the other. Memory takes the name
        // under the account lock, before a session save could write the old one back.
        // The row's time in memory is put back by the purchase save when nothing was stored. Not here: a rename given up
        // after its commit would get the old time with the new row, and every later save of the character would fail.
        Character character = session.Player.Value.Character;
        string oldName = character.Name;
        refusal = NameChangeRules.Refusal.Invalid;
        bool renamed = StoredGift.Give(session, [], [(item.Uid, 1)], alsoSave: save => {
            refusal = save.RenameCharacter(session.AccountId, session.CharacterId, newName, character);
            return refusal == NameChangeRules.Refusal.None;
        }, afterCommit: () => character.Name = newName, refused: () => refusal == NameChangeRules.Refusal.Taken,
            writeBack: save => save.RenameCharacter(session.AccountId, session.CharacterId, oldName, character) == NameChangeRules.Refusal.None);
        if (!renamed) {
            // The name was free, but the use was not stored: the text of a change that did not go through.
            (StringCode code, string[] args) = NameChangeRules.Text(refusal == NameChangeRules.Refusal.None ? NameChangeRules.Refusal.Invalid : refusal, newName);
            session.Send(NoticePacket.MessageBox(new InterfaceText(code, args)));
            return;
        }

        // KMS2's order: the item, the answer, then the guild's and each club's member name (Guild 12, Club 27, sent
        // by the world's player update to every member online). It sends nothing for the names kept in mails, market
        // listings and the like; those keep the name they were written with.
        session.Send(CharacterListPacket.NameChanged(session.CharacterId, newName));
        session.PlayerInfo.SendUpdate(new PlayerUpdateRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Name = newName,
        });
    }

    private static void HandlePremiumClubCoupon(GameSession session, Item item) {
        Dictionary<string, string> parameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);

        if (!parameters.ContainsKey("period") || !int.TryParse(parameters["period"], out int hours)) {
            return;
        }

        Account account = session.Player.Value.Account;
        bool started = !session.Config.IsPremiumClubActive();
        long before = account.PremiumTime;
        long after = ConfigManager.PremiumTimeAfter(before, hours, DateTime.Now);
        if (!StoredGift.UseForCharacter(session, item, set: () => account.PremiumTime = after, unset: () => account.PremiumTime = before)) {
            StoredGift.SendNotStored(session, item);
            return;
        }
        session.Config.PremiumTimeChanged(started);
    }

    // KMS2 answers a box used through RequestItemUse with the inventory packets only (and the gacha script for a
    // gacha box); ItemBox is the answer to RequestItemBox, the multi-open dialog.
    private static void HandleSelectItemBox(GameSession session, IByteReader packet, Item item) {
        session.ItemBox.Open(item, selection: packet.ReadUnicodeString());
        session.ItemBox.Reset();
    }

    // A box used from the bag is answered by the inventory packets alone; the client reads ItemBox only for its
    // multi-open dialog (CSceneStateGame::OnItemBox), so a refused box is logged here.
    private void HandleOpenItemBox(GameSession session, Item item) {
        ItemBoxError error = session.ItemBox.Open(item);
        if (error is not ItemBoxError.ok) {
            Logger.Debug("Item box {ItemId} not opened: {Error} (parameters {Parameters})", item.Id, error, item.Metadata.Function?.Parameters);
        }
        session.ItemBox.Reset();
    }

    private static void HandleOpenGacha(GameSession session, IByteReader packet, Item item) {
        string amountString = packet.ReadUnicodeString();
        session.ItemBox.Open(item, amountString == "multi" ? 10 : 1);
        session.ItemBox.Reset();
    }

    private static void HandleOpenItemBoxLullu(GameSession session, IByteReader packet, Item item) {
        string amountString = packet.ReadUnicodeString();
        ItemBoxError error = session.ItemBox.OpenLulluBox(item, amountString.Contains("multi") ? 10 : 1, autoPay: amountString.Contains("autoPay"));
        session.Send(ItemBoxPacket.Open(item.Id, session.ItemBox.BoxCount, error));
        session.ItemBox.Reset();
    }

    private static void HandleOpenItemBoxLulluSimple(GameSession session, IByteReader packet, Item item) {
        string amountString = packet.ReadUnicodeString();
        ItemBoxError error = session.ItemBox.OpenLulluBoxSimple(item, amountString == "multi" ? 10 : 1);
        session.Send(ItemBoxPacket.Open(item.Id, session.ItemBox.BoxCount, error));
        session.ItemBox.Reset();
    }

    private static void HandleItemRepackingScroll(GameSession session, Item item) {
        session.Send(ItemRepackPacket.Open(item.Uid));
    }

    private static void HandleItemChangeBeauty(GameSession session, Item item) {
        session.Send(ItemUsePacket.BeautyCoupon(session.Player.Value.ObjectId, item.Uid));
    }

    private void HandleInstallBillBoard(GameSession session, IByteReader packet, Item item) {
        string[] fieldParameters = packet.ReadUnicodeString().Split("'");
        if (session.Field == null) {
            return;
        }
        // Every refusal answers the dialog's install banner (PlayerHost mode 7) instead of nothing.
        // The dialog checks the title and the description with the text mask (CheckBillboardTitle, CheckBillboardDescription,
        // uiitembillboarddialog.cpp:549; mask 0xD8).
        if (!BillboardRules.TextAllowed(fieldParameters)
            || BanWordStorage.ContainsBannedWord(fieldParameters[0], BanTextChecks.Text)
            || BanWordStorage.ContainsBannedWord(fieldParameters[1], BanTextChecks.Text)) {
            session.Send(PlayerHostPacket.BillboardInstallResult(BillboardRules.InstallResult(false, true, true)));
            return;
        }

        Dictionary<string, string> functionParameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);
        if (!functionParameters.ContainsKey("interactID") || !int.TryParse(functionParameters["interactID"], out int interactId) ||
            !functionParameters.ContainsKey("durationSec") || !int.TryParse(functionParameters["durationSec"], out int durationSec) ||
            !functionParameters.ContainsKey("model") || !functionParameters.ContainsKey("normal") || !functionParameters.ContainsKey("reactable")) {
            session.Send(PlayerHostPacket.BillboardInstallResult(BillboardRules.InstallResult(true, false, true)));
            return;
        }

        string globalId = Guid.NewGuid().ToString();
        var interactMesh = new Ms2InteractMesh(interactId, session.Player.Position, session.Player.Rotation);
        var billboard = new InteractBillBoardObject("BillBoard_" + globalId, interactMesh, session.Player.Value.Character) {
            Title = fieldParameters[0],
            Description = fieldParameters[1],
            PublicHouse = fieldParameters[2].Equals("1"),
            CreationTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ExpirationTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + durationSec,
            BoardUid = BillboardRules.NextBoardUid(),
            Model = functionParameters["model"],
            Asset = functionParameters.TryGetValue("asset", out string? parameter) ? parameter : string.Empty,
            NormalState = functionParameters["normal"],
            Reactable = functionParameters["reactable"],
            Scale = BillboardRules.Scale(functionParameters.GetValueOrDefault("scale")),
        };

        FieldInteract? fieldInteract = session.Field.AddInteract(interactMesh, billboard);
        if (fieldInteract == null) {
            session.Send(PlayerHostPacket.BillboardInstallResult(BillboardRules.InstallResult(true, true, false)));
            return;
        }
        session.ConditionUpdate(ConditionType.install_billboard, targetLong: session.Field.MapId);
        session.Field.Broadcast(InteractObjectPacket.Add(fieldInteract.Object));
        session.Item.Inventory.Consume(item.Uid, 1);
        session.Send(PlayerHostPacket.BillboardInstallResult(BillboardRules.InstallResult(true, true, true)));
    }

    private static void HandleOpenMassive(GameSession session, IByteReader packet, Item item) {
        if (session.Field == null) {
            return;
        }
        string password = packet.ReadUnicodeString();
        if (password.Length > OpenMassive.MaxPasswordLength) {
            return;
        }
        Dictionary<string, string> parameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);

        // weddingParty (the wedding hall items 20001698-20001702) is not handled: no client or data source says what
        // it changes.
        if (!parameters.ContainsKey("fieldID") || !int.TryParse(parameters["fieldID"], out int fieldId) ||
            !parameters.ContainsKey("portalDurationTick") || !int.TryParse(parameters["portalDurationTick"], out int portalDurationTick)) {
            return;
        }

        // A quest portal is sent to its owner only (FieldQuestPortal), so another player's is not in this client's
        // field and does not count here.
        List<FieldPortal> portals = session.Field.GetPortals()
            .Where(portal => portal is not FieldQuestPortal questPortal || questPortal.Owner == session.Player)
            .ToList();
        Vector3 position = session.Player.Position;
        bool inPortalBox = portals.Any(portal => PortalRules.InBox(position, portal.Position, portal.Rotation, portal.Value.Dimension, portal.Value.Offset, 0));
        int namedPortals = portals.Count(portal => !string.IsNullOrEmpty(portal.OwnerName));
        if (!OpenMassive.CanOpen(session.Field.FieldType == FieldType.Default, session.Player.IsDead, inPortalBox, namedPortals)) {
            return;
        }

        if (!session.Item.Inventory.Consume(item.Uid, 1)) {
            throw new InvalidOperationException($"Failed to consume item: {item.Uid}");
        }
        session.Send(PlayerHostPacket.StartMiniGame(session.PlayerName, fieldId));
        FieldPortal portal = session.Field.SpawnEventPortal(session.Player, fieldId, portalDurationTick, password, OpenMassive.MaxCount(parameters));
        session.Field.UsePortal(session, portal.Value.Id, password);
    }

    private static void HandleDefenseGuard(GameSession session, Item item) {
        int[] npcParameters = item.Metadata.Function?.Parameters.Split(',').Select(int.Parse).ToArray() ?? [];
        if (npcParameters.Length < 3) {
            return;
        }

        int npcId = npcParameters[0];
        int lifeSpanSeconds = npcParameters[1];
        int distance = npcParameters[2];

        if (!session.NpcMetadata.TryGet(npcId, out NpcMetadata? npcMetadata)) {
            return;
        }

        Vector3 position = session.Player.Transform.Position + session.Player.Transform.FrontAxis * distance;
        // TODO: Do we check Z?
        FieldNpc? fieldNpc = session.Field?.SpawnNpc(npcMetadata, position, session.Player.Rotation, playerSummon: true);
        if (fieldNpc == null || session.Field is null) {
            return;
        }
        session.Field.Broadcast(FieldPacket.AddNpc(fieldNpc));
        session.Field.Broadcast(ProxyObjectPacket.AddNpc(fieldNpc));
        session.Field.RemoveNpc(fieldNpc.ObjectId, TimeSpan.FromSeconds(lifeSpanSeconds));
        session.Item.Inventory.Consume(item.Uid, 1);
    }

    // A Royale Experience Tonic (SurvivalLevelExp, <v SurvivalExp="N"/>): the client registers no function for it, so
    // UseItem (unit_140d1ae30 @0x140d1bd60) sends the plain use. The tonic is taken and its exp added to the survival
    // level; at the last level (chosen), without its exp, or when the exp with its level rewards was not stored it is
    // kept.
    private static void HandleSurvivalLevelExp(GameSession session, Item item) {
        Dictionary<string, string> xmlParameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);
        if (!xmlParameters.TryGetValue("SurvivalExp", out string? value) || !long.TryParse(value, out long exp) || exp <= 0) {
            return;
        }
        if (!MapleSurvivalProgress.CanAddItemExp(session) || session.Item.Inventory.Get(item.Uid) == null) {
            return;
        }
        // The tonic is stored as used with the exp and its level rewards (one transaction), then taken from the bag.
        MapleSurvivalProgress.AddItemExp(session, exp, item.Uid);
    }

    // SurvivalScan (30001099 "Position Tracker", `<v duration="10000" isAnnounce="false"/>`): the client sends the plain
    // use. The constant SurvivalScanAdditionalID (71000052 in KR) is the item's effect: the item's icon, a 10 s buff with
    // the winner's visual effect, allowed in Maple Survival, no stats. No client code reads the constant or a tracked
    // position packet, so the effect is all the item does. Chosen here: only a participant still playing a running game
    // with SurvivalContents01 on can use it; otherwise, or when the effect does not start, the item is kept.
    private static void HandleSurvivalScan(GameSession session, Item item) {
        if (!SurvivalRules.On(session.ServerTableMetadata.FeatureTable) ||
            session.Field?.Survival?.Playing(session.CharacterId) != true || session.Player.IsDead) {
            return;
        }
        int effectId = session.ServerTableMetadata.ConstantsTable.SurvivalScanAdditionalID;
        Dictionary<string, string> xmlParameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);
        int durationMs = xmlParameters.TryGetValue("duration", out string? value) && int.TryParse(value, out int duration) && duration > 0
            ? duration : -1;
        if (effectId <= 0 || !session.Player.Buffs.AddBuff(session.Player, session.Player, effectId, 1, session.Field!.FieldTick,
                durationMs: durationMs, notifyField: true)) {
            return;
        }
        session.Item.Inventory.Consume(item.Uid, 1);
    }

    // The client sends the use only outside a tutorial field (s_tutorial_levelup_item_not_use), for a target above
    // the character's level (s_err_cannot_already_target_level_potion) and while alive (LevelPotion,
    // unit_140d1ae30_itemfunctiondispatch.cpp:1567); the server repeats these and keeps the potion. The picked burning
    // levelup character lands where a level up by exp would: the target plus its GetBonusLevel (the KR jumping potion
    // targets the event's begin level, which adds none).
    private static void HandleLevelPotion(GameSession session, Item item) {
        Dictionary<string, string> xmlParameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);
        if (!xmlParameters.ContainsKey("targetLevel") || !short.TryParse(xmlParameters["targetLevel"], out short target) || target <= 0) {
            return;
        }
        if (session.Field == null || session.Field.Metadata.Property.TutorialType != 0 || target <= session.Player.Value.Character.Level
            || session.Player.IsDead) {
            return;
        }

        int lastClearEpicQuestId = 0;
        if (xmlParameters.TryGetValue("lastClearEpic", out string? lastEpicQuestId) && !int.TryParse(lastEpicQuestId, out lastClearEpicQuestId)) {
            lastClearEpicQuestId = 0;
        }

        // KMS2 takes the potion out of the bag first, then sends the level up.
        if (!session.Item.Inventory.Consume(item.Uid, 1)) {
            return;
        }

        // The level up of any other way, with the potion's quests before the trophies. The burning levelup's flags are
        // stored with the level, the potion taken, the quests and the trophies in one save (below): stored on their own
        // at once, a crash before the session save kept them with the old level and the potion back.
        session.Exp.SetLevel(target, () => session.Quest.LevelPotion(session.Player.Value.Character.Level - 1, lastClearEpicQuestId), storeFlags: false);
        if (!session.TrySavePurchase(db => {
                if (!db.SavePlayer(session.Player)) {
                    return false;
                }
                session.Item.Inventory.Save(db);
                session.Quest.Save(db);
                session.GameEvent.Save(db);
                // The level's trophies, with the points their grades gave (the config).
                session.Config.Save(db);
                session.Achievement.Save(db);
                return true;
            })) {
            Serilog.Log.Error("Level potion {ItemUid} of {CharacterId}: the level and its flags not stored at once", item.Uid, session.CharacterId);
        }
    }

    // The client checks all of this before it sends the use (CanCreateReactor); the server repeats the event,
    // field, daily count and free cell checks.
    private static void HandleCreateReactor(GameSession session, Item item) {
        if (session.Field == null || !int.TryParse(item.Metadata.Function?.Parameters, out int reactorId)) {
            return;
        }
        if (!session.TableMetadata.ReactorTable.Entries.TryGetValue(reactorId, out ReactorTable.Entry? metadata)) {
            return;
        }
        if (!ReactorEvent.Check(session, metadata, out Maple2.Model.Game.Event.GameEvent? gameEvent)) {
            return;
        }
        // The client counts the day's rewards, not placements or reactors standing (CheckReactorGameEvent), so a
        // character may place another reactor while one stands; each reward checks the count again (StateReact).
        if (!session.Field.TryAddReactor(metadata, session.Player.Position, session.CharacterId, out FieldReactor? reactor)) {
            return;
        }
        if (!session.Item.Inventory.Consume(item.Uid, 1)) {
            session.Field.RemoveReactor(reactor.ObjectId);
            return;
        }

        // Reactor mode 5 is the client's only use of a reactor's create animation (state 0x3d, sub state 0x9e);
        // chosen here: the placer plays it once the reactor stands.
        session.Send(ReactorPacket.StartReact(metadata.Id));
    }

    // A Blessing Charm (function WeddingExpItem, no parameter): the client has no rule of its own for it and sends the
    // plain use. The marriage's exp log gets the reward table's weddingExpItem exp (350 in KR) in this partner's line,
    // once in 30 days; the charm is taken only then, stored with the exp (UseWeddingExpItem).
    private static void HandleWeddingExpItem(GameSession session, Item item) {
        if (session.Item.Inventory.Get(item.Uid) == null) {
            return;
        }
        session.Marriage.UseWeddingExpItem(item.Uid);
    }

    // A festival item (FestivalEvent, unit_140d1ae30 FUN_140d1f030): the client sends the plain use only in a field
    // its fieldID lists (0: any), while the game event its gameEvent names runs, and, when its itemUseType is not 0,
    // while a festival of that use type runs. The use opens its dropItem, an individual drop box; the reward is
    // the server's, chosen here: the box's items, the item taken once.
    private void HandleFestivalEvent(GameSession session, Item item) {
        if (session.Field == null) {
            return;
        }
        Dictionary<string, string> parameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);
        if (!parameters.TryGetValue("dropItem", out string? dropItem) || !int.TryParse(dropItem, out int boxId) ||
            !session.ServerTableMetadata.IndividualDropItemTable.Entries.ContainsKey(boxId)) {
            return;
        }
        int[] fieldIds = parameters.GetValueOrDefault("fieldID", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(id => int.TryParse(id, out int fieldId) ? fieldId : -1).ToArray();
        int useType = int.TryParse(parameters.GetValueOrDefault("itemUseType"), out int type) ? type : 0;
        bool eventRunning = Enum.TryParse(parameters.GetValueOrDefault("gameEvent"), out GameEventType eventType) && session.FindEvent(eventType).Count > 0;
        int[] festivalTypes = session.FindEvent(GameEventType.Festival)
            .Select(gameEvent => gameEvent.Metadata.Data).OfType<Festival>().Select(festival => festival.UseType).ToArray();
        if (!FestivalUsable(fieldIds, session.Field.MapId, eventRunning, useType, festivalTypes)) {
            return;
        }
        // The item and the rows of the box's items are stored in one transaction (StoredGift). Before, the box's items
        // were written after the take's own save, so a crash or a failed write in between lost them.
        if (!StoredGift.Give(session, session.Field.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, boxId).ToList(), [(item.Uid, 1)])) {
            Logger.Warning("Festival item {ItemId} of {CharacterId} not stored, nothing taken or given", item.Id, session.CharacterId);
        }
    }

    internal static bool FestivalUsable(int[] fieldIds, int mapId, bool eventRunning, int useType, int[] festivalTypes) =>
        fieldIds.Any(id => id == 0 || id == mapId) && eventRunning && (useType == 0 ? festivalTypes.Length > 0 : festivalTypes.Contains(useType));

    private void HandleHongBao(GameSession session, Item item) {
        Dictionary<string, string> xmlParameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);
        if (!xmlParameters.ContainsKey("itemId") || !int.TryParse(xmlParameters["itemId"], out int itemId) ||
            !xmlParameters.ContainsKey("totalCount") || !int.TryParse(xmlParameters["totalCount"], out int totalCount) ||
            !xmlParameters.ContainsKey("totalUser") || !int.TryParse(xmlParameters["totalUser"], out int totalUser) ||
            !xmlParameters.ContainsKey("durationSec") || !int.TryParse(xmlParameters["durationSec"], out int durationSec)) {
            return;
        }
        // Chosen here: an envelope with no items or no users to share them (no KR envelope has one) is kept; it gave
        // the opener a share of 0. No field keeps it too.
        if (totalCount < 1 || totalUser < 1 || session.Field == null) {
            return;
        }
        // The envelope and the opener's share are stored together, and the others can claim only then. Before, the
        // envelope was stored taken first, so a share that could not be written was lost.
        FieldManager field = session.Field;
        HongBao hongBao = field.CreateHongBao(session.Player, item.Id, itemId, totalUser, durationSec, totalCount);
        Item? share = hongBao.Claim(session.Player);
        if (share == null) {
            Logger.Error("Red envelope {ItemId}: no item {ShareId} to share, the envelope is kept", item.Id, itemId);
            return;
        }
        int amount = share.Amount;
        if (!StoredGift.Give(session, [share], [(item.Uid, 1)])) {
            Logger.Warning("Red envelope {ItemId} of {CharacterId} not stored, nothing taken or given", item.Id, session.CharacterId);
            return;
        }
        field.AddHongBao(hongBao, amount);
    }

    private void HandleAddAdditionalEffect(GameSession session, Item item) {
        if (session.Field is null) return;
        int[] parameters = item.Metadata.Function?.Parameters.Split(',').Select(int.Parse).ToArray() ?? [];
        if (parameters.Length < 2) {
            return;
        }

        int effectId = parameters[0];
        short effectLevel = (short) parameters[1];
        // Chosen here: an effect not in the data, or one the character is immune to (CheckImmunity: a buff it holds
        // lists the id or its category), adds nothing; the item is kept. The client sends a plain use and shows nothing
        // either way.
        if (!session.Player.Buffs.AddBuff(session.Player, session.Player, effectId, effectLevel, session.Field.FieldTick, notifyField: true)) {
            return;
        }
        session.Item.Inventory.Consume(item.Uid, 1);
    }

    // An expansion coupon: "rows,tab", the tab by the client's tab name (CItemTabNameTable). The coupon is the whole
    // price; a name the client does not know expands nothing.
    private void HandleExpandInventory(GameSession session, Item item) {
        string[] parameters = item.Metadata.Function?.Parameters.Split(',') ?? [];
        if (parameters.Length < 2 || !int.TryParse(parameters[0], out int amount)) {
            return;
        }

        InventoryType? inventoryType = ExpandInventoryTab(parameters[1]);
        if (inventoryType == null) {
            Logger.Warning("ExpandInven item {ItemId} names no inventory tab: {Parameters}", item.Id, item.Metadata.Function?.Parameters);
            return;
        }

        if (!session.Item.Inventory.Expand(inventoryType.Value, amount, coupon: item)) {
            // Else the coupon's use was not stored, which Expand has answered.
            if (!session.Item.Inventory.CanExpand(inventoryType.Value, amount)) {
                session.Send(ItemUsePacket.MaxInventory());
            }
            return;
        }

        session.Send(ItemUsePacket.ExpandInventory());
    }

    internal static InventoryType? ExpandInventoryTab(string name) {
        return name.Trim().ToLowerInvariant() switch {
            "game" or "equip" => InventoryType.Gear,
            "skin" => InventoryType.Outfit,
            "summon" => InventoryType.Mount,
            "material" => InventoryType.Catalyst,
            "life" => InventoryType.FishingMusic,
            "quest" => InventoryType.Quest,
            "gem" or "gemstone" => InventoryType.Gemstone,
            "misc" or "etc" => InventoryType.Misc,
            "mastery" => InventoryType.LifeSkill,
            "pet" => InventoryType.Pets,
            "activeskill" => InventoryType.Consumable,
            "coin" => InventoryType.Currency,
            "badge" => InventoryType.Badge,
            "lapenshard" => InventoryType.Lapenshard,
            "piece" => InventoryType.Fragment,
            _ => null,
        };
    }

    private void HandleQuestScroll(GameSession session, Item item) {
        Dictionary<string, string> xmlParameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);
        if (!xmlParameters.ContainsKey("questID")) {
            Logger.Warning("QuestScroll item {ItemId} is missing questID parameter", item.Id);
            return;
        }

        int[] questIds = xmlParameters["questID"].Split(',').Select(int.Parse).ToArray();
        foreach (int questId in questIds) {
            if (!session.QuestMetadata.TryGet(questId, out QuestMetadata? metadata)) {
                Logger.Warning("QuestScroll item {ItemId} has invalid questID {QuestId}", item.Id, questId);
                return;
            }
            if (!session.Quest.CanStart(metadata)) {
                Logger.Warning("QuestScroll item {ItemId} has questID {QuestId} that cannot be started", item.Id, questId);
                return;
            }
        }

        // All of its quests start, stored with the scroll taken, or none: a scroll gives up to 35. A refusal (their items do
        // not fit the bag) is answered with the quest's own text, and the scroll stays.
        QuestError error = session.Quest.StartAll(questIds, [(item.Uid, 1)]);
        if (error != QuestError.none) {
            session.Send(QuestPacket.Error(error));
            return;
        }

        session.Send(ItemUsePacket.QuestScroll(item.Id));
    }

    // UIPartyDialog onPartyRecall: the party window's recall button casts StateRecall, then uses the scroll.
    private void HandleRecallParty(GameSession session, Item item) {
        if (!session.Party.Recall()) {
            return;
        }

        session.Item.Inventory.Consume(item.Uid, 1);
    }

    // RecallGuild (unnamed/unit_140d1ae30_itemfunctiondispatch.cpp): the client casts StateRecall, then uses the scroll.
    // OpenBank and CallBlackMarket (unit_140d1ae30_itemfunctiondispatch.cpp) start the client's cash call
    // (CCashCallManager @0x140b03d70 / @0x140b03980, cashcallmanager.cpp). At its end StateCashCall::SendRequest sends
    // this plain item use with the price, 0, as text. The client refuses a dead player, and the market also refuses a
    // field whose cashCall market flag is off. The items are 1-slot passes (1, 7 or 30 days, or no end) and are kept.
    // The answer opens the window: StorageInventory 14 (CStore::OnReset, store.cpp:869) opens the bank 0x4e47, which
    // asks for its items itself (StorageInventory Load), and BlackMarket 9 (CBlackMarketMan::OnBlackMarket,
    // blackmarketman.cpp:143) opens the black market 0x4e97.
    private static void HandleOpenBank(GameSession session, Item item) {
        if (!CashCallRules.CanOpenBank(session.Player.IsDead)) {
            return;
        }

        session.Send(StorageInventoryPacket.OpenDialog());
        session.BankOpened = true;
        StartCashCallCooldown(session, item);
    }

    private static void HandleCallBlackMarket(GameSession session, Item item) {
        if (session.Field is null || !CashCallRules.CanCallBlackMarket(session.Player.IsDead, session.Field.Metadata.CashCall?.Market == true)) {
            return;
        }

        session.Send(BlackMarketPacket.Open());
        StartCashCallCooldown(session, item);
    }

    // The item's skill (<skill skillID>) carries the cooldown of a cash call item: KR's bank passes 30 s (group
    // 100000017), black market passes 60 s (group 100000006), the guild recall 60 s and the wedding recall 120 s. The
    // client's CanUseItem (@0x140d1b610) refuses the item while that skill, or its cooldown group, is cooling; the
    // cash call casts no skill to the server, so the server keeps the cooldown itself: a use inside it is refused
    // without an answer, and a use that is carried out starts it and sends it to the client.
    private static SkillMetadata? CashCallSkill(GameSession session, Item item) {
        return item.Metadata.Skill is { Id: > 0 } skill && session.SkillMetadata.TryGet(skill.Id, Math.Max((short) 1, skill.Level), out SkillMetadata? metadata)
            ? metadata : null;
    }

    private static bool CashCallCooling(GameSession session, Item item) {
        SkillMetadata? skill = CashCallSkill(session, item);
        return skill != null && session.Field != null && session.Config.BlockingCooldown(skill, session.Field.FieldTick) != null;
    }

    private static void StartCashCallCooldown(GameSession session, Item item) {
        SkillMetadata? skill = CashCallSkill(session, item);
        if (skill == null || session.Field == null || skill.Data.Condition.CooldownTime <= 0) {
            return;
        }
        session.Config.SaveSkillCooldown(skill, session.Field.FieldTick);
        if (session.Config.GetSkillCooldown(skill.Id) is { } cooldown) {
            session.Send(SkillPacket.Cooldown(cooldown));
        }
    }

    // The medic call (CCashCallManager @0x140b03590, cash call kind 5) cures the death penalty. The client starts it
    // only for a live player with a penalty count above 0 (PC m_n10ec, set by RevivalConfirm) on a field whose cashCall
    // medic flag is on; it sends this item use at the cast's end. The answer is RevivalConfirm with count 0:
    // CSceneStateGame::OnRevivalConfirm (scenestategame.cpp:7356) plays the cure effect when a count above 0 goes to 0.
    // The items are stacks of 999 and one is used per cure.
    private static void HandleCallMedic(GameSession session, Item item) {
        if (session.Field is null) {
            return;
        }
        // Only the count, as the client asks: a run-out penalty keeps its count until the next death or revival, and
        // the client still casts the call then; the cure clears that count.
        bool penalty = session.Config.DeathCount > 0;
        if (!CashCallRules.CanCallMedic(session.Player.IsDead, penalty, session.Field.Metadata.CashCall?.Medic == true)) {
            return;
        }
        if (!session.Item.Inventory.Consume(item.Uid, 1)) {
            return;
        }

        session.Config.UpdateDeathPenalty(0);
    }

    // The Rizeta Stone (ResetAbilityCoolTime, 40100028): the client's confirm box (0xc62, tag use_function_item)
    // sends the plain item use. One stone clears the character ability reset cool time.
    private static void HandleResetAbilityCoolTime(GameSession session, Item item) {
        session.Config.ResetCharacterAbilityCoolTime((set, unset) => {
            if (StoredGift.UseForCharacter(session, item, set, unset)) {
                return true;
            }
            StoredGift.SendNotStored(session, item);
            return false;
        });
    }

    // The guild rename ticket (ChangeGuildName): the client's dispatch (@0x140d233d0) opens a name box only for the
    // guild master (else notice 0x416), and its OK (UIMessageBox::HandleChangeGuildNameButton, uimessagebox.cpp:2159)
    // checks the name (not empty, CheckGuildName) and sends the plain item use with the name. The server checks the
    // master and the name as a new guild's, the World renames the guild (refused for a name another guild has), and
    // the ticket is used only then. Each member gets Guild 34, the new name.
    private void HandleChangeGuildName(GameSession session, Item item, IByteReader packet) {
        string name = packet.ReadUnicodeString();
        Guild? guild = session.Guild.Guild;
        if (guild == null) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_null_guild));
            return;
        }
        if (guild.LeaderCharacterId != session.CharacterId) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_no_master));
            return;
        }
        ConstantsTable constants = session.ServerTableMetadata.ConstantsTable;
        if (!GuildRules.IsGuildName(name, constants.GuildNameLengthMin, constants.GuildNameLengthMax, Target.LOCALE) || BanWordStorage.ContainsBannedWord(name, BanTextChecks.Text)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_name_value));
            return;
        }

        // The World is asked once the ticket's use is written, and the use is kept only when the World renamed the
        // guild. Before, the ticket was stored used after the rename, so a use that could not be written renamed the
        // guild for nothing.
        GuildError? error = null;
        bool ranOut = false;
        bool stored = StoredGift.Give(session, [], [(item.Uid, 1)], alsoSave: _ => {
            try {
                GuildResponse response = session.World.Guild(new GuildRequest {
                    RequestorId = session.CharacterId,
                    Rename = new GuildRequest.Types.Rename {
                        GuildId = guild.Id,
                        Name = name,
                    },
                });
                error = (GuildError) response.Error;
            } catch (RpcException ex) when (ex.StatusCode == StatusCode.DeadlineExceeded) {
                // The call ran out: the World may still rename the guild, so the ticket is used as for a rename.
                Logger.Error(ex, "Guild {GuildId} rename ran out: the outcome is unknown, ticket {ItemUid} is used", guild.Id, item.Uid);
                error = GuildError.none;
                ranOut = true;
            } catch (RpcException) {
                error = GuildError.s_guild_err_unknown;
            }
            return error == GuildError.none;
        }, refused: () => error is not (null or GuildError.none));
        if (error != GuildError.none || ranOut) {
            session.Send(GuildPacket.Error(error is null or GuildError.none ? GuildError.s_guild_err_unknown : error.Value));
        }
        if (!stored && error == GuildError.none) {
            Logger.Warning("Guild {GuildId} renamed, but rename ticket {ItemUid} was not used", guild.Id, item.Uid);
        }
    }

    // The pet skin badge a pet extraction makes: the client's gemPetSkinBaseItemID constant
    // (unit_1402ab440_constantsblocks.cpp:1213), not in the server's constants.
    public const int PetSkinBadgeItemId = 70100000;

    // The pet extraction scroll (PetExtraction @0x140d21a10): the client opens UIPetExtractionScrollDialog. A pet
    // dropped on it shows the badge it gives (FUN_140e71d40, uipetextractionscrolldialog.cpp:325: a pet item whose
    // pet allows extraction, the gemPetSkinBaseItemID badge with that pet id), and the confirmed box sends the
    // scroll's use with the pet's uid as text (OnConfirmUseScroll). The pet is kept: the answer names it, and the
    // client shows its success notice only while it finds the pet. One scroll is used for the new badge.
    // With GemPetSkin off (feature 0x6c) the dialog reads no answer (vfunc_79, uipetextractionscrolldialog.cpp:225),
    // so the use is not taken: no scroll is spent and no badge made.
    public const string PetSkinFeature = "GemPetSkin";

    private void HandlePetExtraction(GameSession session, Item item, IByteReader packet) {
        if (session.Field is null || !session.ServerTableMetadata.FeatureTable.IsOn(PetSkinFeature)) {
            return;
        }
        string text = packet.ReadUnicodeString();
        Item? pet = ulong.TryParse(text, out ulong petUid) ? session.Item.Inventory.Get((long) petUid) : null;
        if (pet?.Pet == null || !session.ItemMetadata.TryGetPet(pet.Metadata.Property.PetId, out PetMetadata? petMetadata)
            || !petMetadata.EnableExtraction) {
            session.Send(PetExtractionPacket.Error(PetExtractionError.s_petextraction_invalid));
            return;
        }

        Item? badge = session.Field.ItemDrop.CreateItem(PetSkinBadgeItemId);
        if (badge?.Badge is not { Type: BadgeType.PetSkin }) {
            Logger.Warning("Pet skin badge {ItemId} could not be made", PetSkinBadgeItemId);
            session.Send(PetExtractionPacket.Error(PetExtractionError.s_petextraction_invalid));
            return;
        }
        badge.Badge.PetSkinId = pet.Metadata.Property.PetId;
        if (!session.Item.Inventory.CanAdd(badge)) {
            session.Send(PetExtractionPacket.Error(PetExtractionError.s_petextraction_inventoryfull));
            return;
        }
        // The scroll's take and the badge's row are stored in one transaction (StoredGift). Before, the badge was written
        // after the take's own save, so a crash or a failed write in between lost it with the scroll used.
        StoredGift? gift = StoredGift.Store(session, [badge], [(item.Uid, 1)]);
        if (gift == null) {
            session.Send(PetExtractionPacket.Error(PetExtractionError.s_petextraction_invalid));
            return;
        }

        Item? added = null;
        gift.Hand(entry => added = entry);
        if (added == null) {
            Logger.Warning("Pet extraction used scroll {ItemUid}, but its badge waits for the next login", item.Uid);
            session.Send(PetExtractionPacket.Error(PetExtractionError.s_petextraction_invalid));
            return;
        }
        session.Send(PetExtractionPacket.Extracted(pet.Uid, added.Uid, pet.Metadata.Property.PetId));
    }

    // The dungeon reward pouch (OpenDungeonItemBox @0x140d24e70): the client opens its confirm box only for a room
    // that exists and has a reward count left, and the confirmed box sends the plain item use. One pouch is used.
    private static void HandleOpenDungeonItemBox(GameSession session, Item item) {
        if (session.Field is null || item.Metadata.Function is null) {
            return;
        }
        DungeonRoomMetadata? room = session.Dungeon.RewardPouchRoom(item.Metadata.Function.Parameters);
        if (room is null || item.IsExpired() || item.Amount < 1) {
            return;
        }

        // The pouch, the reward count and the rewards are stored together.
        session.Dungeon.OpenRewardPouch(room, session.Field, item.Uid);
    }

    // The pet training kits (PetTraining, 64000001-64000008): the item opens UIItemPetTrainingDialog (0x4f12,
    // uiitempettrainingdialog.cpp), which takes a pet item of pet type 1 below the top level and shows the level and
    // exp the kit's offsetExp gives. Its confirm (after s_msg_transfer_bind_pet_training for an unbound pet with a
    // binding rule) sends the plain item use with the pet's uid as text. The server checks the same, uses one kit,
    // binds the pet and gives the exp as a fusion does (ResponsePet 10, and 11 on a level up), then sends mode 13,
    // which completes the dialog.
    private static void HandlePetTraining(GameSession session, Item item, IByteReader packet) {
        if (!long.TryParse(packet.ReadUnicodeString().Trim(), out long petUid)) {
            return;
        }
        long gain = PetFusionRules.TrainingExp(XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters));
        if (gain <= 0) {
            return;
        }

        Item? pet;
        Item trained;
        int oldLevel;
        bool bound;
        lock (session.Item) {
            pet = session.Pet?.Pet.Uid == petUid ? session.Pet.Pet : session.Item.Inventory.Get(petUid, InventoryType.Pets);
            if (pet?.Pet == null || !session.ItemMetadata.TryGetPet(pet.Metadata.Property.PetId, out PetMetadata? petMetadata)) {
                return;
            }
            int maxLevel = session.ServerTableMetadata.ConstantsTable.PetMaxLevel;
            if (!PetFusionRules.IsTrainingTarget(petMetadata.Type, pet.Pet.Level, maxLevel)) {
                return;
            }
            oldLevel = pet.Pet.Level;
            (int level, long exp) = PetFusionRules.Apply(session.TableMetadata.PetExpTable, pet.Pet.Level, pet.Pet.Exp, pet.Rarity,
                pet.Metadata.Limit.Level, gain, maxLevel);
            trained = pet.Clone();
            (trained.Pet!.Level, trained.Pet.Exp) = ((short) level, exp);
            bound = trained.Transfer?.Bind(session.Player.Value.Character) == true;
        }

        // The kit, the exp and the binding are one store (ItemChange).
        if (!ItemChange.Store(session, pet, trained, [(item.Uid, 1)])) {
            StoredGift.SendNotStored(session, item);
            return;
        }
        if (bound) {
            session.Send(ItemBindPacket.For(pet, inBag: session.Item.Inventory.Get(pet.Uid) != null));
        }
        SendPetExp(session, pet, oldLevel);
        session.Send(PetPacket.TrainingComplete());
    }

    // A pet's new exp, and its new level when it has one.
    private static void SendPetExp(GameSession session, Item pet, int oldLevel) {
        session.Send(PetPacket.Fusion(session.Player.ObjectId, pet));
        if (pet.Pet!.Level == oldLevel) {
            return;
        }
        session.Send(PetPacket.LevelUp(session.Player.ObjectId, pet));
        if (session.Pet?.Pet.Uid == pet.Uid) {
            // The summoned pet's stats count in the owner's totals.
            session.Player.Stats.Refresh();
            PetManager.SendItemUpdate(session, pet);
        }
    }

    // The pet fusion stones (AddPetEXP, 30000915 and 9 more, 30000915 "Increase pet experience by 3,000"): the client has no
    // handler or pet picker for the function, so a use is the plain item use (invenslot.cpp:848-853 -> TryUseItem
    // -> the dispatch miss in FUN_140d1bd60 -> Unk_Inventory::RequestUseItem with an empty text). The stone goes to
    // the summoned pet as the same stone does as a fusion fodder (PetFusionRules.BookExp, ResponsePet 10, and 11 on
    // a level up). Without a summoned pet, or one fusion takes no exp for (IsTarget), the stone stays.
    private static void HandleAddPetExp(GameSession session, Item item) {
        long gain = PetFusionRules.BookExp(item.Metadata.Function);
        if (gain <= 0) {
            return;
        }

        Item? pet;
        Item grown;
        int oldLevel;
        lock (session.Item) {
            pet = session.Pet?.Pet;
            if (pet?.Pet == null || !session.ItemMetadata.TryGetPet(pet.Metadata.Property.PetId, out PetMetadata? petMetadata)) {
                return;
            }
            int maxLevel = session.ServerTableMetadata.ConstantsTable.PetMaxLevel;
            if (!PetFusionRules.IsTarget(petMetadata.Type, pet.Pet.Level, maxLevel)) {
                return;
            }
            oldLevel = pet.Pet.Level;
            (int level, long exp) = PetFusionRules.Apply(session.TableMetadata.PetExpTable, pet.Pet.Level, pet.Pet.Exp, pet.Rarity,
                pet.Metadata.Limit.Level, gain, maxLevel);
            grown = pet.Clone();
            (grown.Pet!.Level, grown.Pet.Exp) = ((short) level, exp);
        }

        // The stone and the exp are one store (ItemChange).
        if (!ItemChange.Store(session, pet, grown, [(item.Uid, 1)])) {
            StoredGift.SendNotStored(session, item);
            return;
        }
        SendPetExp(session, pet, oldLevel);
    }

    private void HandleRecallGuild(GameSession session, Item item) {
        if (!session.Guild.Recall()) {
            return;
        }

        session.Item.Inventory.Consume(item.Uid, 1);
        StartCashCallCooldown(session, item);
    }

    private void HandleRecallWedding(GameSession session, Item item) {
        if (!session.Marriage.Recall()) {
            return;
        }

        session.Item.Inventory.Consume(item.Uid, 1);
        StartCashCallCooldown(session, item);
    }

    // The client's ItemActiveCodiTab: the parameter is the number of days, 0 = no end. It asks before sending and
    // refuses by itself when the tab has no end already or the period would pass CodiTabMaxDay.
    private void HandleItemActiveCodiTab(GameSession session, Item item) {
        if (session.Field is null) return;
        if (!int.TryParse(item.Metadata.Function?.Parameters, out int days)) {
            Logger.Warning("ItemActiveCodiTab item {ItemId} has an invalid parameter", item.Id);
            return;
        }

        Character character = session.Player.Value.Character;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!SkinTabPeriod.TryActivate(character.SkinTabStart, character.SkinTabEnd, now, days, Constant.CodiTabMaxDay, out long start, out long end)) {
            return;
        }
        (long oldStart, long oldEnd) = (character.SkinTabStart, character.SkinTabEnd);
        if (!StoredGift.UseForCharacter(session, item, set: () => (character.SkinTabStart, character.SkinTabEnd) = (start, end),
                unset: () => (character.SkinTabStart, character.SkinTabEnd) = (oldStart, oldEnd))) {
            StoredGift.SendNotStored(session, item);
            return;
        }

        session.Field.Broadcast(ItemUsePacket.ActiveCodiTab(session.Player.ObjectId, start, end, (long) days * SkinTabPeriod.SecondsPerDay));
    }

    // The client's OpenItemBoxLimitedQuantity: an item box with a per-item cooldown between uses
    // (xml parameter cooldownTime, seconds). The client drops an early use without sending it; a GM has no cooldown.
    private static void HandleOpenItemBoxLimitedQuantity(GameSession session, Item item) {
        Dictionary<string, string> parameters = XmlParseUtil.GetParameters(item.Metadata.Function?.Parameters);
        int cooldownSeconds = parameters.TryGetValue("cooldownTime", out string? cooldown) && int.TryParse(cooldown, out int seconds) ? seconds : 0;
        if (!session.ItemBox.TryStartCooldown(item.Id, cooldownSeconds, Environment.TickCount64, session.Player.Value.Account.AdminPermissions)) {
            return;
        }

        ItemBoxError error = session.ItemBox.Open(item);
        session.Send(ItemBoxPacket.Open(item.Id, session.ItemBox.BoxCount, error));
        session.ItemBox.Reset();
    }

    // UIItemPetBoxDialog::SendOpenBox: "single" or "multi" (10 boxes).
    private static void HandleOpenPetBox(GameSession session, IByteReader packet, Item item) {
        string amountString = packet.ReadUnicodeString();
        session.ItemBox.OpenPetBox(item, amountString == "multi" ? 10 : 1);
        session.ItemBox.Reset();
    }

    // UIItemTreasureMapDialog's submit: the item use with "free" when the npc opened the dialog free, else no text. One
    // map leaves the bag, the cost is taken and one roll of every group of the map's drop box is given (the free box
    // 330001824 has more than one group); the answer shows the first item, the dialog has room for one.
    // Without a box, a rolled item, the cost or room for every rolled item, nothing is taken and the dialog goes back
    // to its list.
    private void HandleTreasureMap(GameSession session, IByteReader packet, Item item) {
        bool free = packet.ReadUnicodeString() == TreasureMapRules.FreeArgument;
        // The dialog sends "free" only when the npc opened it free.
        if (free && !session.TreasureMapFree) {
            session.Send(ItemScriptPacket.TreasureMapFailed());
            return;
        }
        if (!TreasureMapRules.TryPick(item.Metadata.Function?.Parameters, free, out int boxId, out long cost)) {
            session.Send(ItemScriptPacket.TreasureMapFailed());
            return;
        }
        // The cost is held here without a packet (the map's packet goes out before it was taken, and a spend on
        // another thread could come in between), given back when nothing is given; the packet goes where the take was.
        if (cost > 0 && !session.Currency.TryTakeMeso(cost, notify: false)) {
            session.Send(ItemScriptPacket.TreasureMapFailed());
            return;
        }

        List<Item> rewards = session.Field!.ItemDrop.GetIndividualDropItems(session, session.Player.Value.Character.Level, boxId).ToList();
        // The room is checked for the whole roll before the map is taken. The map, the cost and the rewards' rows are
        // stored in one transaction (StoredGift). Before, the rewards were written after the take's own save, so a
        // crash or a failed write in between lost them with the cost paid.
        // The cost comes back under the store's account lock: a session save waiting for it wrote the wallet with the
        // cost paid for nothing.
        StoredGift? gift = null;
        if (rewards.Count > 0 && session.Item.Inventory.TakesAll(rewards)) {
            gift = StoredGift.Store(session, rewards, [(item.Uid, 1)], undo: () => session.Currency.ReturnMeso(cost, notify: false));
        } else {
            session.Currency.ReturnMeso(cost, notify: false);
        }
        if (gift == null) {
            session.Send(ItemScriptPacket.TreasureMapFailed());
            return;
        }

        if (cost > 0) {
            session.Currency.NotifyMeso();
        }
        gift.Hand();
        Item shown = rewards.First();
        session.Send(ItemScriptPacket.TreasureMapResult(shown.Id, shown.Rarity));
    }

    // CashAttendEvent: starts the AttendGift event whose item requirement names this item (AttendanceRules.StartByItem)
    // for the requirement's days, and uses up the item. The client gets the start in Attendance 6, which adds it to
    // its map of started events, then Attendance 7 with the event id, which selects the event in the gift window
    // (uiattendgiftdialog.cpp:363). The start and the used item are stored at once in one transaction.
    private void HandleCashAttendEvent(GameSession session, Item item) {
        List<(int Id, AttendGift Data)> events = session.FindEvent(GameEventType.AttendGift)
            .Where(gameEvent => gameEvent.Metadata.Data is AttendGift)
            .Select(gameEvent => (gameEvent.Id, (AttendGift) gameEvent.Metadata.Data))
            .ToList();
        (AttendanceRules.ItemStart result, int eventId) = AttendanceRules.StartByItem(events, item.Id,
            id => session.GameEvent.Peek(GameEventUserValueType.AttendanceItemStartEnd, id) != null);
        switch (result) {
            case AttendanceRules.ItemStart.NotFound:
                session.Send(AttendancePacket.Error(AttendanceError.s_attendGift_item_attend_not_found_evnet));
                return;
            case AttendanceRules.ItemStart.AlreadyStarted:
                session.Send(AttendancePacket.Error(AttendanceError.s_attendGift_item_attend_already_used));
                return;
        }

        GameEvent? gameEvent = session.FindEvent(eventId);
        if (gameEvent?.Metadata.Data is not AttendGift attendGift) {
            return;
        }
        long end = AttendanceRules.ItemStartEnd(DateTime.Now.ToEpochSeconds(), attendGift.Requirement!.Value2, gameEvent.EndTime);
        // The used item and the start are stored at once, together or not at all. Left to the session save, a save
        // of the whole bag before it (a rename, a gender change, a committed add merging into the stack) stored the
        // used item without the start, so a crash then lost both the item and the start.
        var stored = new GameEventUserValue(GameEventUserValueType.AttendanceItemStartEnd, end, eventId);
        stored.SetValue(end.ToString());
        bool taken = false;
        if (!session.TrySavePurchase(db => {
                if (!db.SaveGameEventUserValues(session.CharacterId, [stored])) {
                    return false;
                }
                if (!session.Item.Inventory.SaveConsumed(db, item.Uid, 1)) {
                    return false;
                }
                // Under the account lock, so no session save between the commit and memory writes the old value.
                db.AfterCommit(() => {
                    taken = session.Item.Inventory.ConsumeStored(item.Uid, 1);
                    session.GameEvent.Get(GameEventUserValueType.AttendanceItemStartEnd, eventId, end);
                    session.GameEvent.Set(eventId, GameEventUserValueType.AttendanceItemStartEnd, end);
                });
                return true;
            })) {
            return;
        }
        // Not taken: the item left the bag between its save and the commit (the bag lock is not held across the
        // transaction). The player sees the event started and the reply as usual; the row is stored as spent, but the
        // item where it went keeps its amount in memory, so that place's next save writes the use back and the player
        // keeps the one item. Not closed here; logged so it is seen.
        if (!taken) {
            Logger.Error("CashAttendEvent {ItemUid}: the start was stored but the item was not taken from the bag of {CharacterId}", item.Uid, session.CharacterId);
        }
        session.Send(AttendancePacket.StartedEvents([(eventId, end)]));
        session.Send(AttendancePacket.SelectEvent(eventId));
    }

    // The client's QuestStart: parameter "questId[,level]", level 10 when it is absent or 0. The client checks the
    // level and the quest state, then asks before sending.
    private void HandleQuestStart(GameSession session, Item item) {
        if (!ItemUseParameters.TryParseQuestStart(item.Metadata.Function?.Parameters, out int questId, out short level)) {
            Logger.Warning("QuestStart item {ItemId} has an invalid parameter", item.Id);
            return;
        }
        if (session.Player.Value.Character.Level < level) {
            return;
        }
        // Stored taken with the started quest (see HandleQuestScroll). A refused start is answered with the quest's own text,
        // as a quest scroll's is.
        QuestError error = session.Quest.Start(questId, take: [(item.Uid, 1)]);
        if (error != QuestError.none) {
            session.Send(QuestPacket.Error(error));
        }
    }

    // Stores the bag at once after an item use whose outcome is stored at once. Not under the bag lock.
    private static void StoreBag(GameSession session, string use, Item item) {
        if (!session.TrySavePurchase(db => {
                session.Item.Inventory.Save(db);
                return true;
            })) {
            Serilog.Log.Error("Item use ({Use}) {ItemUid} of {CharacterId}: done, the bag not stored with it", use, item.Uid, session.CharacterId);
        }
    }

    private void HandleCallAirTaxi(GameSession session, IByteReader packet, Item item) {
        if (session.Field is null) return;
        string mapIdString = packet.ReadUnicodeString();

        if (!int.TryParse(mapIdString, out int mapId)) {
            Logger.Warning("Invalid map ID: {MapId}", mapIdString);
            return;
        }

        if (!TaxiHandler.CheckMapCashCall(session, mapId, session.Field.MapMetadata)) {
            return;
        }

        bool advanced = item.Metadata.Property.Tag == ItemTag.air_taxi_advanced;
        int tickets = TaxiRules.TicketCost(advanced, session.Player.Value.Unlock.Maps.Contains(mapId));
        if (tickets <= 0) {
            return; // the client refuses this itself (s_err_cash_taxi_need_advanced_ticket, a client-only string)
        }
        session.WhenMapReadyAlive(mapId, 0, 0, () => RideForTickets(session, mapId, item, tickets));
    }

    private void RideForTickets(GameSession session, int mapId, Item item, int tickets) {
        // The tickets are counted before the field change and used after it, only when it went: they used to be used
        // first, so a refused change (FieldEnter's error box) used them up.
        bool held = tickets == 1
            ? item.IsSpendable() && item.Amount >= 1 && session.Item.Inventory.Get(item.Uid) == item
            : session.Item.Inventory.SpendableCount(ItemTag.air_taxi_advanced) >= tickets;
        if (!held) {
            session.Send(NoticePacket.MessageBox(StringCode.s_err_lack_itemcount));
            return;
        }

        // A move to another server undone after the tickets were used (its save after them did not store) gets them
        // back, before a last save that refusal may lead to: the stacks used, as they were (InventoryManager.PutBack).
        // Before, copies of the used ticket came back: the tag's take can use other ticket ids or other binding and
        // expiry, so a bound or expiring ticket came back as a fresh one of another kind, and when the bag could not
        // take them they were mailed (stored at once, beside the rows the failed save left the character's).
        // A stack used up is counted destroyed (item_destroy) at once: the count is put back with the stacks.
        List<(Item Item, int Amount)>? used = null;
        GameSession.ConditionMark? destroyed = null;
        session.SendFieldEnter(session.PaidFieldChange(mapId, () => {
            destroyed = session.MarkCondition(ConditionType.item_destroy);
            used = session.Item.Inventory.ConsumeToPutBack(tickets == 1
                ? [(item.Uid, 1)]
                : session.Item.Inventory.PlanConsume([new IngredientInfo(ItemTag.air_taxi_advanced, tickets)]));
            if (used == null) {
                Logger.Error("Air taxi to {MapId}: {Tickets} ticket(s) counted for {CharacterId} could not be used", mapId, tickets, session.CharacterId);
            }
        }, unpay: () => {
            if (used != null && !session.Item.Inventory.PutBack(used)) {
                Logger.Error("Air taxi to {MapId}: {Tickets} ticket(s) of {CharacterId} not given back after the refused move", mapId, tickets, session.CharacterId);
            }
            if (destroyed != null) {
                session.PutBackCondition(destroyed);
            }
            used = null;
            destroyed = null;
        }));
    }
}
