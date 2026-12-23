using System.Text.RegularExpressions;
using System.Xml;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Serilog;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Game.PacketHandlers;

public class UserChatHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.UserChat;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required WorldClient World { private get; init; }
    public required GameStorage GameStorage { private get; init; }
    public required ServerTableMetadataStorage ServerTableMetadata { private get; init; }
    private ConstantsTable Constants => ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        if (session.Field is null) return;
        var type = packet.Read<ChatType>();
        string message = packet.ReadUnicodeString();
        string recipient = packet.ReadUnicodeString();
        long clubId = packet.ReadLong();

        // Handle ChatCommands. A whisper or club line is the text after the client's own "/w name" or "/club name"
        // (UIMessenger, uimessenger.cpp:4377-4440), sent as typed, so a "/" there is part of the line.
        if (message.StartsWith('/') && type != ChatType.WhisperTo && type != ChatType.Club) {
            session.CommandHandler.Invoke(message[1..]);
            return;
        }

        // The client checks its restrictions (FindBlockedAction(2)) before it sends any chat line; the whisper reject
        // is its own answer, not a line.
        if (type != ChatType.WhisperReject && RefuseBlockedChat(session)) {
            return;
        }

        if (ChatRestriction.Rejects(Constants, type, message)) {
            return;
        }
        if (RefuseUnusableSticker(session, message)) {
            return;
        }
        if (RefuseFlood(session, type, message, Environment.TickCount64)) {
            return;
        }
        ICollection<long> itemUids = LinkedItemUids(session, message);

        switch (type) {
            case ChatType.Normal:
                HandleNormal(session, message, itemUids);
                break;
            case ChatType.WhisperTo:
                HandleWhisper(session, message, recipient, itemUids);
                break;
            case ChatType.WhisperReject:
                // Sent by the client itself, not said by the player.
                HandleWhisperReject(session, recipient);
                return;
            case ChatType.Party:
                HandleParty(session, message, itemUids);
                break;
            case ChatType.Guild:
                HandleGuild(session, message, itemUids);
                break;
            case ChatType.GuildNotice:
                HandleGuild(session, message, itemUids, notice: true);
                break;
            case ChatType.World:
                HandleWorld(session, message, itemUids);
                break;
            case ChatType.Channel:
                HandleChannel(session, message, itemUids);
                break;
            case ChatType.Super:
                HandleSuper(session, message, itemUids);
                break;
            case ChatType.Club:
                HandleClub(session, message, clubId, itemUids);
                break;
            case ChatType.Wedding:
                HandleWedding(session, message, itemUids);
                break;
            case ChatType.UgcEvent:
                // The home OX quiz line (kind 22) is the server's announcement of the event (texttohtml.cpp:575,
                // joinUGCEvent link); the client never sends it, so one from a client goes nowhere.
                return;
            case ChatType.MicroGame:
                // The client sends it only from the rock-paper-scissors state (UIMicroGameRps::OnRandChat, state
                // 0x3c, uimicrogamerps.cpp:1007), which an RPS event's banner opens; with no such event running the
                // line goes nowhere.
                if (!session.FindEvent(GameEventType.RPS).Any(gameEvent => gameEvent.IsActive())) {
                    return;
                }
                // KMS2 gives the line back to the field with the same type and channel 0.
                session.Field.Broadcast(ChatPacket.Message(session.Player.Value, ChatType.MicroGame, message));
                break;
        }

        session.ConditionUpdate(ConditionType.chat, targetLong: session.Field.MapId);
    }

    // A live restriction that blocks chat (kind 2 Penalty, kind 6) refuses the line with the client's own text.
    internal static bool RefuseBlockedChat(GameSession session) {
        StringCode? refusal = AccountBlockRules.ChatRefusal(session.AccountBlocks ?? [], DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (refusal == null) {
            return false;
        }
        session.Send(ChatPacket.Alert(refusal.Value));
        return true;
    }

    // The client's spam restriction (ChatRestriction, for the types it covers), then the rate limit of the line's
    // type (CharacterLimits: whispers, and every other typed line). A refused line goes nowhere; the player gets the
    // client's own spam notice with the seconds to wait (s_chat_restrict_*, the rate limit's with
    // s_chat_restrict_addtime). A GM is not rate limited; the spam restriction holds for everyone, as before.
    internal bool RefuseFlood(GameSession session, ChatType type, string message, long now) {
        if (ChatRestriction.Covers(type)) {
            ChatRestriction.Result result = session.ChatRestriction.Check(Constants, message, now);
            if (!result.Allowed) {
                if (session.Limits.FloodLog.Count(now) is > 0 and int count) {
                    Logger.Information("Chat line dropped by the spam restriction: {Player} ({CharacterId}), type {Type} ({Count} since the last line)",
                        session.PlayerName, session.CharacterId, type, count);
                }
                session.Send(NoticePacket.Message(new InterfaceText(result.Notice, result.Seconds.ToString())));
                return true;
            }
        }
        return RefuseRate(session, type, now);
    }

    // The rate limit of the line's type alone. Group chat lines take from the chat one as well (GroupChatHandler).
    internal static bool RefuseRate(GameSession session, ChatType type, long now) {
        if (CharacterLimits.Exempt(session.Player.AdminPermissions)) {
            return false;
        }
        if (session.Limits.For(type) is not { } bucket) {
            return false;
        }
        session.Limits.Used(now);
        if (!bucket.TryTake(now, out long waitMs)) {
            if (session.Limits.FloodLog.Count(now) is > 0 and int count) {
                Log.Logger.ForContext<UserChatHandler>().Information("Chat line dropped by the rate limit: {Player} ({CharacterId}), type {Type} ({Count} since the last line)",
                    session.PlayerName, session.CharacterId, type, count);
            }
            session.Send(NoticePacket.Message(new InterfaceText(StringCode.s_chat_restrict_addtime, ((waitMs + 999) / 1000).ToString())));
            return true;
        }
        return false;
    }

    // The client posts only a sticker it may use (IsEmoticonUsable, ChatSticker 3 answered first): a line with another
    // one (not held, or its group's time run out) goes nowhere, with the client's print failure notice.
    internal static bool RefuseUnusableSticker(GameSession session, string message) {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (int stickerId in ChatStickerRules.InLine(message)) {
            int? groupId = session.TableMetadata.ChatStickerTable.Entries.TryGetValue(stickerId, out ChatStickerMetadata? metadata) ? metadata.GroupId : null;
            if (!ChatStickerRules.Usable(session.Player.Value.Unlock.StickerSets, groupId, now)) {
                session.Send(ChatStickerPacket.Error(ChatStickerError.s_msg_chat_emoticon_print_failed));
                return true;
            }
        }
        return false;
    }

    // The channel int of a player's own line (normal, party, guild, whisper): KMS2 sends the sender's channel from a
    // field that is no instance and 0 from an instanced one (home, dungeon, instanced map).
    internal static int LineChannel(GameSession session) {
        return session.Field is { FieldInstance.Type: InstanceType.none } ? GameServer.GetChannel() : 0;
    }

    private static void HandleNormal(GameSession session, string message, ICollection<long> itemUids) {
        if (itemUids.Count > 0) {
            List<Item> items = [];
            using GameStorage.Request db = session.GameStorage.Context();
            foreach (long itemUid in itemUids) {
                Item? item = db.GetItem(itemUid);
                if (item != null) {
                    items.Add(item);
                }
            }
            if (items.Count > 0) {
                session.Field?.Broadcast(MessengerBrowserPacket.Link(items.ToArray()));
            }
        }

        session.Field?.Broadcast(ChatPacket.Message(session.Player.Value, ChatType.Normal, message, LineChannel(session)));
    }

    private void HandleWhisper(GameSession session, string message, string recipient, ICollection<long> itemUids) {
        // Names are looked up without case (GetCharacterId), so the own name in another case is the sender too.
        if (string.Equals(recipient, session.PlayerName, StringComparison.OrdinalIgnoreCase)) {
            session.Send(ChatPacket.Alert(StringCode.s_whisper_err_myself));
            return;
        }

        using GameStorage.Request db = GameStorage.Context();
        long characterId = db.GetCharacterId(recipient);
        if (!session.PlayerInfo.GetOrFetch(characterId, out PlayerInfo? info)) {
            session.Send(ChatPacket.Alert(StringCode.s_whisper_err_target));
            return;
        }

        var request = new ChatRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Name = session.PlayerName,
            Message = message,
            ItemUids = { itemUids },
            Gm = AdminLevel.IsGm(session.Player.AdminPermissions),
            Picture = session.Player.Value.Character.Picture,
            Channel = LineChannel(session),
            Whisper = new ChatRequest.Types.Whisper { RecipientId = info.CharacterId, RecipientName = recipient },
        };

        try {
            World.Chat(request);
            // The sender's own copy names the recipient; KMS2 sends account and character id 0 in it.
            session.Send(ChatPacket.Whisper(0, 0, info.Name, request.Message));
        } catch (RpcException ex) {
            switch (ex.StatusCode) {
                case StatusCode.PermissionDenied:
                    session.Send(ChatPacket.WhisperReject(info.AccountId, info.CharacterId, info.Name, 0));
                    return;
                default:
                    // Offline, or a server that does not answer: the line did not go out either way.
                    session.Send(ChatPacket.Alert(StringCode.s_err_cannot_find_user));
                    return;
            }
        }
    }

    // Chat kind 6: the client's whisper block option answers a received whisper, naming its sender. Only a player
    // whose whisper reached this session is sent the notice, on whatever channel it is now.
    private void HandleWhisperReject(GameSession session, string recipient) {
        if (!session.WhisperedBy.TryRemove(recipient, out long characterId)) {
            return;
        }

        var request = new ChatRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Name = session.PlayerName,
            Channel = LineChannel(session),
            Whisper = new ChatRequest.Types.Whisper { RecipientId = characterId, RecipientName = recipient, Reject = true },
        };

        try {
            World.Chat(request);
        } catch (RpcException) { }
    }

    private void HandleParty(GameSession session, string message, ICollection<long> itemUids) {
        if (session.Party.Party == null) {
            return;
        }

        var request = new ChatRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Name = session.PlayerName,
            Message = message,
            ItemUids = { itemUids },
            Gm = AdminLevel.IsGm(session.Player.AdminPermissions),
            Channel = LineChannel(session),
            Party = new ChatRequest.Types.Party {
                PartyId = session.Party.Id,
            },
        };

        try {
            World.Chat(request);
        } catch (RpcException) { }
    }

    // notice: the guild megaphone (kind 18). The client sends it only with the rank permission 0x800 (SendAlert) and
    // otherwise prints string 0x415; KMS2 gives the line to the guild with channel 0.
    private void HandleGuild(GameSession session, string message, ICollection<long> itemUids, bool notice = false) {
        if (session.Guild.Guild == null) {
            return;
        }
        if (notice && !session.Guild.HasPermission(session.CharacterId, GuildPermission.SendAlert)) {
            return;
        }

        var request = new ChatRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Name = session.PlayerName,
            Message = message,
            ItemUids = { itemUids },
            Gm = AdminLevel.IsGm(session.Player.AdminPermissions),
            Channel = notice ? 0 : LineChannel(session),
            Guild = new ChatRequest.Types.Guild {
                GuildId = session.Guild.Id,
                Notice = notice,
            },
        };

        try {
            World.Chat(request);
        } catch (RpcException) { }
    }

    // The line costs a free world chat coupon when one is held, else the merets (less a SaleChat discount). The cost
    // goes with the hand-off to the World in one step: a line the World does not take (unreachable) keeps both.
    private void HandleWorld(GameSession session, string message, ICollection<long> itemUids) {
        var request = new ChatRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Name = session.PlayerName,
            Message = message,
            ItemUids = { itemUids },
            Gm = AdminLevel.IsGm(session.Player.AdminPermissions),
            Channel = GameServer.GetChannel(),
            World = new ChatRequest.Types.World(),
        };

        // An expired coupon is no coupon (Find skips it, and Consume would refuse it after the line went out).
        Item? voucher = session.Item.Inventory.Find(ItemTag.FreeWorldChatCoupon).FirstOrDefault();
        if (voucher != null) {
            if (!SendToWorld(session, request)) {
                return;
            }
            if (!session.Item.Inventory.ConsumeAtOnce(voucher.Uid, 1)) {
                Logger.Error("World chat coupon {Uid} of {CharacterId} was not taken", voucher.Uid, session.CharacterId);
                return;
            }
            session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_worldchat_use_coupon));
            return;
        }

        // The price the client's confirm box shows: the highest running SaleChat rate, rounded down.
        int meretCost = EventSaleRules.ChatMeretPrice(Constants.MeratConsumeWorldChat,
            EventSaleRules.SaleChatRates(session.FindEvent(GameEventType.SaleChat)).World);

        if (!session.Currency.TryTakeMeret(meretCost, notify: false)) {
            session.Send(ChatPacket.Alert(StringCode.s_err_lack_merat));
            return;
        }
        if (!SendToWorld(session, request)) {
            session.Currency.ReturnMeret(meretCost);
            return;
        }
        session.Currency.NotifyMeretTaken(meretCost);
        session.SavePurchase(); // the line is out: a crash before the next session save would give it for nothing
    }

    // How long a paid line waits for the World. The inventory is not locked meanwhile (the field thread needs it).
    internal static readonly TimeSpan ChatDeadline = TimeSpan.FromSeconds(10);

    // Hands a paid line to the World; false when it did not take it (unreachable, or refused), and the line counts as
    // not sent. A call that ran out may still have gone out to the channels: it counts as sent, paid for.
    private bool SendToWorld(GameSession session, ChatRequest request) {
        try {
            World.Chat(request, deadline: DateTime.UtcNow + ChatDeadline);
            return true;
        } catch (RpcException ex) when (ex.StatusCode == StatusCode.DeadlineExceeded) {
            Logger.Error(ex, "Chat {Type} of {CharacterId} ran out: the line may be out, it is paid for", request.ChatCase, session.CharacterId);
            return true;
        } catch (RpcException ex) {
            Logger.Error(ex, "Chat {Type} of {CharacterId} was not sent", request.ChatCase, session.CharacterId);
            return false;
        }
    }

    private void HandleChannel(GameSession session, string message, ICollection<long> itemUids) {
        // As the world line: an expired coupon is no coupon (Find skips it). Filter kept it, and Consume refused it,
        // so a held expired coupon (KR 20300080 and 20302776 expire) refused every channel line, merets or not.
        Item? voucher = ChannelChatCoupon(session);
        if (voucher != null) {
            if (!session.Item.Inventory.ConsumeAtOnce(voucher.Uid, 1)) {
                session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_err_invalid_item));
                return;
            }
            session.Send(NoticePacket.Notice(NoticePacket.Flags.Alert | NoticePacket.Flags.Message, StringCode.s_channelchat_use_coupon));
        } else {
            int meretCost = EventSaleRules.ChatMeretPrice(Constants.MeratConsumeChannelChat,
                EventSaleRules.SaleChatRates(session.FindEvent(GameEventType.SaleChat)).Channel);

            if (!session.Currency.TryTakeMeret(meretCost)) {
                session.Send(ChatPacket.Alert(StringCode.s_err_lack_merat));
                return;
            }
            session.SavePurchase();
        }

        // The linked items go first, as in the other lines; channel chat sent none, so its item links showed nothing.
        if (itemUids.Count > 0) {
            using GameStorage.Request db = session.GameStorage.Context();
            Item[] items = itemUids.Select(db.GetItem).OfType<Item>().ToArray();
            if (items.Length > 0) {
                session.ChannelBroadcast(MessengerBrowserPacket.Link(items));
            }
        }
        session.ChannelBroadcast(ChatPacket.Message(session.AccountId, session.CharacterId, session.PlayerName, ChatType.Channel, message, gm: AdminLevel.IsGm(session.Player.AdminPermissions), channel: GameServer.GetChannel()));
    }

    internal static Item? ChannelChatCoupon(GameSession session) {
        return session.Item.Inventory.Find(ItemTag.FreeChannelChatCoupon).FirstOrDefault();
    }

    // The megaphone item the player selected (SuperChat Select), if it is still in the inventory with the function
    // of the line's kind. Otherwise the selection is dropped and the player told so.
    private static Item? SelectedMegaphone(GameSession session, ItemFunction function) {
        if (session.SuperChatId == 0) {
            return null;
        }

        Item? item = session.Item.Inventory.Find(session.SuperChatItemId).FirstOrDefault();
        if (item?.Metadata.Function?.Type == function) {
            return item;
        }
        Deselect(session);
        session.Send(ChatPacket.Alert(item == null ? StringCode.s_err_lack_super_coupon : StringCode.s_err_invalid_item));
        return null;
    }

    private static void Deselect(GameSession session) {
        session.SuperChatId = 0;
        session.SuperChatItemId = 0;
        session.Send(SuperChatPacket.Deselect(session.Player.ObjectId));
    }

    // A super chat line takes the selected SuperWorldChat item; the client sends a selected wedding megaphone as
    // kind 25, so kind 16 with one is refused.
    private void HandleSuper(GameSession session, string message, ICollection<long> itemUids) {
        Item? superChatItem = SelectedMegaphone(session, ItemFunction.SuperWorldChat);
        if (superChatItem == null) {
            return;
        }

        var request = new ChatRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Name = session.PlayerName,
            Message = message,
            ItemUids = { itemUids },
            Gm = AdminLevel.IsGm(session.Player.AdminPermissions),
            Channel = GameServer.GetChannel(),
            Super = new ChatRequest.Types.Super { ItemId = session.SuperChatId },
        };

        SendWithMegaphone(session, superChatItem, request);
    }

    // A megaphone line takes its item only after the World took the line: a line the World does not take keeps the
    // item and its selection. The item is looked at again first (gone or expired since it was selected: no line).
    private void SendWithMegaphone(GameSession session, Item megaphone, ChatRequest request) {
        Item? held = session.Item.Inventory.Get(megaphone.Uid);
        if (held == null || held.IsExpired() || !SendToWorld(session, request)) {
            return;
        }
        if (!session.Item.Inventory.ConsumeAtOnce(megaphone.Uid, 1)) {
            Logger.Error("Megaphone {Uid} of {CharacterId} was not taken", megaphone.Uid, session.CharacterId);
        }
        Deselect(session);
    }

    private void HandleClub(GameSession session, string message, long clubId, ICollection<long> itemUids) {
        if (!session.Clubs.ContainsKey(clubId)) {
            session.Send(ChatPacket.Alert(StringCode.s_err_cannot_find_club));
            return;
        }

        var request = new ChatRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Name = session.PlayerName,
            Message = message,
            ItemUids = { itemUids },
            Gm = AdminLevel.IsGm(session.Player.AdminPermissions),
            Club = new ChatRequest.Types.Club { ClubId = clubId },
        };

        try {
            World.Chat(request);
        } catch (RpcException) { }
    }

    // Chat kind 25, the wedding megaphone: the client sends it from the super chat tab with a selected WeddingChat
    // item (UIMessenger SendChat, uimessenger.cpp:4219). The line goes to every channel like super chat and carries
    // the sender's reservation, so readers can follow its link to the ceremony. Without a reserved hall, or once the
    // hall is over, the item stays and the sender gets the client's text.
    private void HandleWedding(GameSession session, string message, ICollection<long> itemUids) {
        Item? item = SelectedMegaphone(session, ItemFunction.WeddingChat);
        if (item == null) {
            return;
        }

        Marriage marriage = session.Marriage.Marriage;
        WeddingHall hall = session.Marriage.WeddingHall;
        StringCode? error = WeddingInviteRules.WeddingChatError(hall.Id, marriage.Status, hall.CeremonyTime,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Model.WeddingCeremony.EnterWindowSeconds);
        if (error != null) {
            session.Send(ChatPacket.Alert(error.Value));
            return;
        }

        var request = new ChatRequest {
            AccountId = session.AccountId,
            CharacterId = session.CharacterId,
            Name = session.PlayerName,
            Message = message,
            ItemUids = { itemUids },
            Gm = AdminLevel.IsGm(session.Player.AdminPermissions),
            Channel = GameServer.GetChannel(),
            Wedding = new ChatRequest.Types.Wedding {
                ItemId = session.SuperChatId,
                MarriageId = marriage.Id,
                PackageId = hall.PackageId,
                HallId = hall.PackageHallId,
                CeremonyTime = hall.CeremonyTime,
                // The hall's fixed roles, as in the invitation mail: the session's partners are relative to it.
                Groom = hall.ReserverName,
                Bride = hall.PartnerName,
            },
        };

        SendWithMegaphone(session, item, request);
    }

    // The links of one line that are looked up; what follows stays text. The input box counts a link's text, a name in
    // brackets, against the length of the line (ChatRestriction.TooLong): a line of 50 or 100 characters has far fewer, one
    // of a client table with a longer line can have more.
    internal const int MaxLinks = 40;

    internal static ICollection<long> LinkedItemUids(GameSession session, string message) {
        List<long> itemUids = [];

        int links = 0;
        for (Match match = Regex.Match(message, "<A HREF=\"event:[^\"]+\">[^<]+</A>"); match.Success; match = match.NextMatch()) {
            if (++links > MaxLinks) {
                if (session.DropLog.ShouldLog(DateTime.UtcNow, out int drops)) {
                    Log.Logger.ForContext<UserChatHandler>().Warning("Chat line with more than {Max} links: the rest is not looked up ({Session}, account {AccountId}, {Drops} since the last line)",
                        MaxLinks, session, session.AccountId, drops);
                }
                break;
            }
            string linkHtml = System.Net.WebUtility.HtmlDecode(match.Value);
            XmlDocument xml = new();
            try {
                xml.LoadXml(linkHtml);
            } catch (XmlException) {
                continue; // The client writes well-formed links; a broken one links nothing.
            }

            // Select the 'A' node and get the 'HREF' attribute
            XmlNode? aNode = xml.SelectSingleNode("//A");

            string? hrefValue = aNode?.Attributes?["HREF"]?.Value;
            if (hrefValue == null) {
                continue;
            }

            // Remove "event:" and split by comma
            string eventValue = hrefValue.Substring("event:".Length);
            string[] parameters = eventValue.Split(',');

            switch (parameters[0]) {
                case "itemTooltip":
                    if (parameters.Length < 2 || !long.TryParse(parameters[1], out long itemUid)) {
                        continue;
                    }
                    // Can only link items player owns.
                    Item? item = session.Item.Inventory.Get(itemUid) ?? session.Item.Equips.Get(itemUid);
                    if (item != null) {
                        itemUids.Add(item.Uid);
                    }
                    break;
                case "achieveTooltip":
                case "billDialog":
                case "searchFromMeratmarket":
                    break;
            }
        }
        return itemUids;
    }
}
