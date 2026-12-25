using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;
using Maple2.Tools.Extensions;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Game.PacketHandlers;

// On the field thread, as the field thread's handlers change the same inventory, wallet and quests. Some commands
// move the player, and the move saves first (GameSession.Migrate): queued, and the receive thread waits for it
// (FieldPacketHandler.QueueAndWait), as for the channel change.
public class GuildHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.Guild;

    public override bool TryHandleDeferred(GameSession session, IByteReader reader) => QueueAndWait(session, reader);

    // The rate limit of the command's kind (CharacterLimits).
    private static bool Refuse(GameSession session, Command command, long now) => command switch {
        Command.Invite or Command.SendApplication or Command.SendMail => CharacterLimits.RefuseInvite(session, now),
        Command.ListApplications or Command.ListAppliedGuilds or Command.SearchGuilds or Command.SearchGuildName
            or Command.UpdateGiftLog => CharacterLimits.RefuseLookup(session, now),
        Command.UpdateMemberRank or Command.UpdateMemberMessage or Command.UpdateNotice or Command.UpdateRank or Command.UpdateFocus
            => CharacterLimits.RefuseSave(session, now),
        _ => false,
    };

    private enum Command : byte {
        Create = 1,
        Disband = 2,
        Invite = 3,
        RespondInvite = 5,
        Leave = 7,
        Expel = 8,
        UpdateMemberRank = 10,
        UpdateMemberMessage = 13,
        CheckIn = 15,
        // From here on the numbers are the client's CGuildManager senders; they are 2 (up to UpgradeBuff) and
        // 3 (from StartArcade) above the older GMS numbering.
        UpdateLeader = 63,
        UpdateNotice = 64,
        UpdateEmblem = 65,
        IncreaseCapacity = 66, // no client sender found; numbered by the shift of its neighbours
        UpdateRank = 67,
        UpdateFocus = 68,
        SendMail = 71,
        PvpHistory = 74,
        PvpSeason = 75,
        SendApplication = 82,
        CancelApplication = 83,
        RespondApplication = 84,
        ListApplications = 85,
        ListAppliedGuilds = 86,
        SearchGuilds = 87,
        SearchGuildName = 88,
        UseBuff = 90,
        UsePersonalBuff = 91,
        UpgradeBuff = 92,
        StartArcade = 99,
        EnterArcade = 100,
        UpgradeHouseRank = 101,
        UpgradeHouseTheme = 102,
        EnterHouse = 103,
        SendGift = 109,
        UpdateGiftLog = 112,
        Donate = 113,
        UpgradeNpc = 114,
        CreateGuildEvent = 115,
        StartGuildEvent = 116,
        JoinGuildEvent = 120,
    }

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required WorldClient World { private get; init; }
    public required TableMetadataStorage TableMetadata { private get; init; }
    public required BanWordStorage BanWordStorage { private get; init; }
    public required ServerTableMetadataStorage ServerTableMetadata { private get; init; }
    private ConstantsTable Constants => ServerTableMetadata.ConstantsTable;
    // ReSharper restore All
    #endregion

    // Guild handling is on. A field, not a constant, so the check below stays compiled either way.
    private static readonly bool HandlingOn = true;

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();

        if (!HandlingOn) {
            Logger.Debug("Guild command {Command} from {CharacterId} ignored: guild handling is off", command, session.CharacterId);
            return;
        }
        if (Refuse(session, command, Environment.TickCount64)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
            return;
        }
        switch (command) {
            case Command.Create:
                HandleCreate(session, packet);
                return;
            case Command.Disband:
                HandleDisband(session);
                return;
            case Command.Invite:
                HandleInvite(session, packet);
                return;
            case Command.RespondInvite:
                HandleRespondInvite(session, packet);
                return;
            case Command.Leave:
                HandleLeave(session);
                return;
            case Command.Expel:
                HandleExpel(session, packet);
                return;
            case Command.UpdateMemberRank:
                HandleUpdateMemberRank(session, packet);
                return;
            case Command.UpdateMemberMessage:
                HandleUpdateMemberMessage(session, packet);
                return;
            case Command.CheckIn:
                HandleCheckIn(session);
                return;
            case Command.UpdateLeader:
                HandleUpdateLeader(session, packet);
                return;
            case Command.UpdateNotice:
                HandleUpdateNotice(session, packet);
                return;
            case Command.IncreaseCapacity:
                HandleIncreaseCapacity(session);
                return;
            case Command.UpdateRank:
                HandleUpdateRank(session, packet);
                return;
            case Command.UpdateFocus:
                HandleUpdateFocus(session, packet);
                return;
            case Command.SendMail:
                HandleSendMail(session, packet);
                return;
            case Command.PvpHistory:
                HandlePvpHistory(session, packet);
                return;
            case Command.PvpSeason:
                HandlePvpSeason(session);
                return;
            case Command.SendApplication:
                HandleSendApplication(session, packet);
                return;
            case Command.CancelApplication:
                HandleCancelApplication(session, packet);
                return;
            case Command.RespondApplication:
                HandleRespondApplication(session, packet);
                return;
            case Command.ListApplications:
                HandleListApplications(session);
                return;
            case Command.ListAppliedGuilds:
                HandleListAppliedGuilds(session);
                return;
            case Command.SearchGuilds:
                HandleSearchGuilds(session, packet);
                return;
            case Command.SearchGuildName:
                HandleSearchGuildName(session, packet);
                return;
            case Command.UseBuff:
                HandleUseBuff(session, packet);
                return;
            case Command.UsePersonalBuff:
                HandleUsePersonalBuff(session, packet);
                return;
            case Command.UpgradeBuff:
                HandleUpgradeBuff(session, packet);
                return;
            case Command.StartArcade:
                HandleStartArcade(session, packet);
                return;
            case Command.EnterArcade:
                HandleEnterArcade(session, packet);
                return;
            case Command.UpgradeHouseRank:
                HandleUpgradeHouseRank(session, packet);
                return;
            case Command.UpgradeHouseTheme:
                HandleUpgradeHouseTheme(session, packet);
                return;
            case Command.EnterHouse:
                HandleEnterHouse(session);
                return;
            case Command.SendGift:
                HandleSendGift(session, packet);
                return;
            case Command.UpdateGiftLog:
                HandleUpdateGiftLog(session);
                return;
            case Command.Donate:
                HandleDonate(session, packet);
                return;
            case Command.UpgradeNpc:
                HandleUpgradeNpc(session, packet);
                return;
            case Command.CreateGuildEvent:
                HandleCreateGuildEvent(session);
                return;
            case Command.StartGuildEvent:
                HandleStartGuildEvent(session);
                return;
            case Command.JoinGuildEvent:
                HandleJoinGuildEvent(session);
                return;
        }
    }

    private void HandleCreate(GameSession session, IByteReader packet) {
        string guildName = packet.ReadUnicodeString();
        if (session.Guild.Guild != null) {
            return; // Already in a guild.
        }

        if (!GuildRules.IsGuildName(guildName, Constants.GuildNameLengthMin, Constants.GuildNameLengthMax, Target.LOCALE)
            || BanWordStorage.ContainsBannedWord(guildName, BanTextChecks.Text)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_name_value));
            return;
        }

        if (session.Player.Value.Character.Level < Constants.GuildCreateMinLevel) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_not_enough_level));
            return;
        }
        // One that still waits for an earlier guild is settled first: there is one row for it.
        if (!GuildPrice.GiveBack(session)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
            return;
        }
        // The price is taken here, without a packet, and given back on every refusal below: the World's answer
        // takes a while, and a take on another thread meanwhile (a trade) could leave too little for the guild.
        long sends = session.Currency.MesoSends;
        if (!session.Currency.TryTakeMeso(Constants.GuildCreatePrice, notify: false)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_no_money));
            return;
        }
        // The price is stored before the World is asked, with a row the World's store of the guild uses up, so no stop
        // leaves a guild without its price or a price without its guild (GuildPrice).
        if (!GuildPrice.Take(session, Constants.GuildCreatePrice)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
            return;
        }

        bool paid = false;
        try {
            var request = new GuildRequest {
                RequestorId = session.CharacterId,
                Create = new GuildRequest.Types.Create {
                    GuildName = guildName,
                },
            };
            GuildResponse response = World.Guild(request);
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                GuildPrice.GiveBack(session, sends);
                session.Send(GuildPacket.Error(error));
                return;
            }
            if (response.InfoCase != GuildResponse.InfoOneofCase.Guild) {
                GuildPrice.GiveBack(session, sends);
                session.Send(GuildPacket.Error(GuildError.s_guild_err_null_guild));
                return;
            }
            GuildPrice.Paid(session);

            // The answers in the order KMS2 sends them: the name tag (77, from SetGuild), the result (1), the
            // meso, the guild (0), then the founder as a joined member without a notice line (18 with an
            // empty requestor and the notice byte 0) and the founder's data (32). The client's reader of 18
            // (CGuildManager::OnPacketMemberJoined) updates the member the load brought and redraws the
            // guild window.
            // One that is not taken in shows at the next login; the World has it, so its price stays paid.
            if (!session.Guild.SetGuild(response.Guild)) {
                session.Currency.NotifyMeso();
                return;
            }
            session.Send(GuildPacket.Created(guildName));
            session.Currency.NotifyMeso();
            paid = true;

            session.Guild.Load();
            GuildMember? founder = session.Guild.GetMember(session.CharacterId);
            if (founder != null) {
                session.Send(GuildPacket.Joined(string.Empty, founder, notify: false));
                session.Send(GuildPacket.UpdateMember(founder.Info));
            }
            // The founder is the guild's first member: "Join a guild" (70300010) counts for it too.
            session.CountGuildJoin();
        } catch (RpcException ex) {
            // After the guild is founded the price stays paid: a failure past that point (only the count can
            // throw there; Load makes no call) is only logged.
            if (paid) {
                Logger.Error(ex, "Failed after creating guild: {Name}", guildName);
                return;
            }
            // A call that ran out may still found the guild on the World (it shows at the next load): the price is given
            // back a little later then, if no guild took it.
            if (ex.StatusCode == StatusCode.DeadlineExceeded) {
                Logger.Error(ex, "Guild create {Name} of {CharacterId} ran out: the outcome is unknown, the price of {Price} waits for it",
                    guildName, session.CharacterId, Constants.GuildCreatePrice);
                session.Currency.NotifyMeso();
                session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
                GuildPrice.GiveBackSoon(session);
                return;
            }
            GuildPrice.GiveBack(session, sends);
            Logger.Error(ex, "Failed to create guild: {Name}", guildName);
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    private void HandleDisband(GameSession session) {
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        if (session.Guild.Guild.LeaderCharacterId != session.CharacterId) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_no_master));
            return;
        }

        try {
            var request = new GuildRequest {
                RequestorId = session.CharacterId,
                Disband = new GuildRequest.Types.Disband {
                    GuildId = session.Guild.Id,
                },
            };
            GuildResponse response = World.Guild(request);
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.Disbanded());
            session.Guild.RemoveGuild();
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to disband guild");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    private void HandleInvite(GameSession session, IByteReader packet) {
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        string playerName = packet.ReadUnicodeString();
        using GameStorage.Request db = session.GameStorage.Context();
        long characterId = db.GetCharacterId(playerName);
        // No such character: the client's "player not found" text (10, s_guild_err_null_user), not 5 (waiting for an answer).
        if (characterId == 0) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_null_user));
            return;
        }

        try {
            var request = new GuildRequest {
                RequestorId = session.CharacterId,
                Invite = new GuildRequest.Types.Invite {
                    GuildId = session.Guild.Id,
                    ReceiverId = characterId,
                },
            };
            GuildResponse response = World.Guild(request);
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.Invited(playerName));
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to invite {Name} to guild", playerName);
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    private void HandleRespondInvite(GameSession session, IByteReader packet) {
        var invite = packet.ReadClass<GuildInvite>();
        bool accepted = packet.ReadBool();

        // An invite stays open for a while; one accepted after joining another guild must not join a second one.
        if (accepted && session.Guild.Guild != null) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_already_exist));
            return;
        }

        try {
            var request = new GuildRequest {
                RequestorId = session.CharacterId,
                RespondInvite = new GuildRequest.Types.RespondInvite {
                    GuildId = invite.GuildId,
                    Accepted = accepted,
                },
            };
            GuildResponse response = World.Guild(request);
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.InviteReply(invite, accepted));
            switch (response.InfoCase) {
                case GuildResponse.InfoOneofCase.GuildId: // Reject
                    break;
                case GuildResponse.InfoOneofCase.Guild: // Accept
                    session.Guild.SetGuild(response.Guild);
                    session.Guild.Load();
                    session.CountGuildJoin();
                    break;
            }
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to respond to guild invite");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    private void HandleLeave(GameSession session) {
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        try {
            var request = new GuildRequest {
                RequestorId = session.CharacterId,
                Leave = new GuildRequest.Types.Leave {
                    GuildId = session.Guild.Id,
                },
            };
            GuildResponse response = World.Guild(request);
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.Leave());
            session.Guild.RemoveGuild();
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to leave guild");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    private void HandleExpel(GameSession session, IByteReader packet) {
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        string playerName = packet.ReadUnicodeString();
        GuildMember? member = session.Guild.GetMember(playerName);
        if (member == null) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_null_member));
            return;
        }

        try {
            var request = new GuildRequest {
                RequestorId = session.CharacterId,
                Expel = new GuildRequest.Types.Expel {
                    GuildId = session.Guild.Id,
                    ReceiverId = member.CharacterId,
                },
            };
            GuildResponse response = World.Guild(request);
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.Expelled(playerName));
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to expel {Name} from guild", playerName);
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    private void HandleUpdateMemberRank(GameSession session, IByteReader packet) {
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        string playerName = packet.ReadUnicodeString();
        byte rankId = packet.ReadByte();

        if (!session.Guild.HasPermission(session.CharacterId, GuildPermission.EditRank)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_no_authority));
            return;
        }

        // CGuildManager::SendGuildMode10 sends a rank from 1 to the last index; rank 0 is the master's.
        if (!GuildRules.IsAssignableRank(rankId, session.Guild.Guild.Ranks.Count)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_invalid_grade_index));
            return;
        }

        GuildMember? member = session.Guild.GetMember(playerName);
        if (member == null) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_null_member));
            return;
        }
        if (!GuildRules.CanChangeRankOf(member.Rank)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_set_grade_failed));
            return;
        }

        try {
            var request = new GuildRequest {
                RequestorId = session.CharacterId,
                UpdateMember = new GuildRequest.Types.UpdateMember {
                    GuildId = session.Guild.Id,
                    CharacterId = member.CharacterId,
                    Rank = rankId,
                },
            };

            GuildResponse response = World.Guild(request);
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.UpdateMemberRank(playerName, rankId));
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to change the guild rank of {Name}", playerName);
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    private void HandleUpdateMemberMessage(GameSession session, IByteReader packet) {
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        string message = packet.ReadUnicodeString();
        // CGuildManager::SendGuildMode13 runs the text through its ban-text check before it sends, so a banned
        // text on the wire did not come from the client's box: the client's forbidden-word text, the World not asked.
        if (GuildRules.TextBanned(message, BanWordStorage.Checker(BanTextChecks.Text))) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_name_value));
            return;
        }

        try {
            var request = new GuildRequest {
                RequestorId = session.CharacterId,
                UpdateMember = new GuildRequest.Types.UpdateMember {
                    GuildId = session.Guild.Id,
                    CharacterId = session.CharacterId,
                    Message = message,
                },
            };

            GuildResponse response = World.Guild(request);
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }
            // No answer of its own: the client has no case for 13, and its 11 (FUN_1413be670) reads a member
            // name, not the message. The sender learns the new message from the World's broadcast to every
            // member (22, OnPacketSetMemberMessage), which includes the sender.
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to update the guild message of {CharacterId}", session.CharacterId);
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    private void HandleCheckIn(GameSession session) {
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        GuildMember? self = session.Guild.GetMember(session.CharacterId);
        if (self == null) {
            return;
        }

        // The client sends no check-in on the day the member joined or after one today
        // (CGuildManager::SendGuildMode15, guildmanager.cpp:617, with its own texts), so a request that comes
        // anyway gets no answer. The World server tests the same again on its own member.
        long dayStart = GuildRules.DayStart();
        if (!GuildRules.CanCheckIn(self.JoinTime, self.CheckinTime, dayStart)) {
            return;
        }

        try {
            var request = new GuildRequest {
                RequestorId = session.CharacterId,
                CheckIn = new GuildRequest.Types.CheckIn {
                    GuildId = session.Guild.Id,
                },
            };

            GuildResponse response = World.Guild(request);
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }
        } catch (RpcException ex) {
            // The World may have taken the check-in and lost only the answer: it tells the members (UpdateMember with
            // the check-in time) before it answers, so a member that shows today's check-in now is paid, as the player
            // cannot check in again today. Otherwise the World did not take it.
            if (GuildRules.CanCheckIn(self.JoinTime, self.CheckinTime, dayStart)) {
                Logger.Error(ex, "Failed to check in to guild");
                session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
                return;
            }
            Logger.Warning(ex, "Guild check-in of {CharacterId}: the World took it, its answer was lost", session.CharacterId);
        }

        // The day's check-in is the World's, stored there; the exp and the coin are stored at once, together, so only a
        // crash between the World's store and this one loses them, and none gives them again. Refused (a reset being
        // stored), they are given in memory as before; a store whose end is unknown may hold them, and ends the session.
        var pay = new StoredPay(session);
        Action tellExp = pay.Exp(ExpType.guildUserExp, session.Guild.Properties.CheckInPlayerExpRate);
        Item? coin = GuildCoin(session, session.Guild.Properties.CheckInCoin, "check-in");
        StoredGift? gift = StoredGift.Store(session, coin == null ? [] : [coin], alsoSave: pay.Write, undo: pay.TakeBack);
        if (gift == null) {
            if (session.StoreEndUnknown) {
                return;
            }
            pay.AddUnstored();
        }
        session.Send(GuildPacket.CheckedIn());
        session.ConditionUpdate(ConditionType.guild_attendance);
        tellExp();
        if (gift != null) {
            gift.Hand();
        } else if (coin != null && !session.Item.AddOrKeep(coin, true)) {
            Logger.Error("Guild check-in coin of {CharacterId} not given", session.CharacterId);
        }
    }

    // The guild coin of a check-in or a donation, raised by the player's guild coin rate (SpecialAttribute.GuildCoin).
    // The World has taken the request by now: a full bag sends the coin by mail (before, it was dropped).
    private void GiveGuildCoin(GameSession session, long amount, string source) {
        Item? guildCoin = GuildCoin(session, amount, source);
        if (guildCoin != null && !session.Item.AddOrKeep(guildCoin, true)) {
            Logger.Error("Guild {Source} coin of {CharacterId} not given", source, session.CharacterId);
        }
    }

    private Item? GuildCoin(GameSession session, long amount, string source) {
        int coin = KillRate.Apply((int) Math.Min(amount, int.MaxValue), session.Player.Stats.Values[SpecialAttribute.GuildCoin].Multiplier());
        if (coin <= 0) {
            return null;
        }
        Item? guildCoin = session.Field?.ItemDrop.CreateItem(Constant.GuildCoinId, Constant.GuildCoinRarity, coin);
        if (guildCoin == null) {
            Logger.Error("Guild {Source} coin of {CharacterId} not made", source, session.CharacterId);
        }
        return guildCoin;
    }

    private void HandleUpdateLeader(GameSession session, IByteReader packet) {
        string leaderName = packet.ReadUnicodeString();
        // Only leader is allowed to change leader
        if (session.CharacterId != session.Guild.LeaderId) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_no_master));
            return;
        }

        // A name no member has: the client's "member not found" text, as for an expel or a rank change.
        GuildMember? newLeader = session.Guild.GetMember(leaderName);
        if (newLeader == null) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_null_member));
            return;
        }

        try {
            var request = new GuildRequest {
                RequestorId = session.CharacterId,
                UpdateLeader = new GuildRequest.Types.UpdateLeader {
                    GuildId = session.Guild.Id,
                    LeaderId = newLeader.CharacterId,
                },
            };

            GuildResponse response = World.Guild(request);
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.UpdateLeader(leaderName));
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to make {Name} the guild master", leaderName);
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    private void HandleUpdateNotice(GameSession session, IByteReader packet) {
        // CGuildManager::FUN_1413b7c70: the kind of text, then the text.
        byte kind = packet.ReadByte();
        string notice = packet.ReadUnicodeString();
        if (!GuildRules.IsNotice(kind, notice)) {
            return;
        }

        if (!session.Guild.HasPermission(session.CharacterId, GuildPermission.EditNotice)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_no_authority));
            return;
        }
        // The client runs the notice through its ban-text check before it sends (FUN_1413b7c70), as the message (13).
        if (GuildRules.TextBanned(notice, BanWordStorage.Checker(BanTextChecks.Text))) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_name_value));
            return;
        }

        try {
            var request = new GuildRequest {
                RequestorId = session.CharacterId,
                UpdateNotice = new GuildRequest.Types.UpdateNotice {
                    GuildId = session.Guild.Id,
                    Message = notice,
                },
            };

            GuildResponse response = World.Guild(request);
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.UpdateNotice(notice));
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to update the guild notice");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    private void HandleIncreaseCapacity(GameSession session) {

    }

    // CGuildManager::SendGuildMode67: the rank index, then the whole rank with the same index. The client sends
    // it only from the master, for a rank it lists, with a name of at most 15 characters (the m_gradeName input).
    // Its checks: index 0..5 and CGuildGrade::IsValid (rights 0..4095). It also lets an index one above the
    // highest rank through, but its only caller (UIGuildDialog OnChangeGrade) skips every index the guild has no
    // rank for, and the members' reader of the update (OnPacketGradeUpdated) drops an unknown index, so the
    // server takes only ranks that exist.
    private void HandleUpdateRank(GameSession session, IByteReader packet) {
        byte rankId = packet.ReadByte();
        var rank = packet.ReadClass<GuildRank>();

        if (session.Guild.Guild == null) {
            return;
        }
        // The client's default name the window showed goes back as the data's default (GuildRankNameTable.Stored),
        // and is compared as that: a rank that keeps its default name is not checked again, whatever the length of
        // the client's name for it.
        IReadOnlyList<string> defaults = GuildRules.DefaultRankNames(Target.LOCALE);
        GuildRankNameTable rankNames = session.TableMetadata.GuildRankNameTable;
        string name = rankNames.Stored(rankId, rank.Name, defaults);
        // A new name as the client checks it (GuildRules.IsRankName), with the ban words; the stored name is kept
        // as it is (GuildRules.IsRankNameChange).
        string? storedName = session.Guild.Guild.Ranks.FirstOrDefault(stored => stored.Id == rankId)?.Name;
        storedName = storedName == null ? null : rankNames.Stored(rankId, storedName, defaults);
        bool badName = GuildRules.IsRankNameChange(name, storedName)
            && (!GuildRules.IsRankName(name, Target.LOCALE) || BanWordStorage.ContainsBannedWord(name, BanTextChecks.Text));
        if (rank.Id != rankId || rankId >= MaxRanks || (int) rank.Permission is < 0 or > MaxRankPermission || badName) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_invalid_grade_data));
            return;
        }

        try {
            GuildResponse response = World.Guild(new GuildRequest {
                RequestorId = session.CharacterId,
                UpdateRank = new GuildRequest.Types.UpdateRank {
                    GuildId = session.Guild.Id,
                    RankId = rankId,
                    Name = name,
                    Permission = (int) rank.Permission,
                },
            });
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            // CGuildManager::OnPacketGradeChanged: the master's "rank changed" box.
            session.Send(GuildPacket.UpdateRank(rank));
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to update guild rank {RankId} of guild {GuildId}", rankId, session.Guild.Id);
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    private const int MaxRanks = 6;
    private const int MaxRankPermission = 4095;

    // CGuildManager::SendGuildMode68: a byte, listed in the guild search or not, then the focus bits. The client
    // sends it from a member with the invite right (2) when one of the two changed.
    private void HandleUpdateFocus(GameSession session, IByteReader packet) {
        byte listed = packet.ReadByte();
        int focus = packet.ReadInt();
        if (session.Guild.Guild == null || !GuildRules.IsFocus(listed, focus)) {
            return;
        }

        if (!session.Guild.HasPermission(session.CharacterId, GuildPermission.InviteMembers)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_no_authority));
            return;
        }

        try {
            var request = new GuildRequest {
                RequestorId = session.CharacterId,
                UpdateFocus = new GuildRequest.Types.UpdateFocus {
                    GuildId = session.Guild.Id,
                    Listed = listed != 0,
                    Focus = focus,
                },
            };

            GuildResponse response = World.Guild(request);
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.UpdateFocus(listed != 0, (GuildFocus) focus));
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to update the guild focus");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    // CGuildManager::SendGuildMail: a title of 1 to 100 characters and a text of 1 to 2000, sent by a member
    // with the mail right (128). Every other member gets the mail; the reply (71, no body) prints "mail sent".
    private void HandleSendMail(GameSession session, IByteReader packet) {
        string title = packet.ReadUnicodeString();
        string content = packet.ReadUnicodeString();
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }
        if (!session.Guild.HasPermission(session.CharacterId, GuildPermission.SendMail)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_no_authority));
            return;
        }
        if (!MailRules.CanSend(title, content)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
            return;
        }
        // The guild window refuses a banned word in the title or the text before it sends (as the member message):
        // the forbidden-word text, no mail and no mail turn taken.
        if (MailRules.TextBanned(title, content, BanWordStorage.Checker(BanTextChecks.Text))) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_name_value));
            return;
        }
        // Server flood guard against hand-made packets (the client has no wait): one guild mail per sender in
        // GuildRules.MailFloodGuardMilliseconds. World keeps the time, so the guard holds on every channel and
        // over a new login.
        try {
            GuildResponse response = World.Guild(new GuildRequest {
                RequestorId = session.CharacterId,
                TakeMailTurn = new GuildRequest.Types.TakeMailTurn {
                    GuildId = session.Guild.Id,
                },
            });
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to take the guild mail turn");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        foreach (long receiverId in GuildRules.MailReceivers(session.Guild.Guild.Members.Keys, session.CharacterId)) {
            Mail? mail = db.CreateMail(new Mail {
                SenderId = session.CharacterId,
                ReceiverId = receiverId,
                Type = MailType.Guild,
                SenderName = session.PlayerName,
                Title = title,
                Content = content,
            });
            if (mail == null) {
                continue;
            }

            try {
                World.NotifyMail(receiverId, mail.Id);
            } catch (RpcException) { /* the member sees the mail at the next login */ }
        }

        session.Send(GuildPacket.SendMail());
    }

    // The client asks for the history and the season only from the PvP history page (UIGuildDialog::CreatePvpHistoryPage),
    // which needs IsGuildChampionshipOpen; GameEventGuildChampionship::OnStart (gameevent.cpp:3109) opens it only with
    // feature 0x110 on, named GuildPvP (featuremanager.cpp:674). With the feature off both requests are dropped.
    public const string PvpFeature = "GuildPvP";

    // Both house requests return at once with GuildHouse01 off (CGuildManager::FUN_1413ba820 and FUN_1413babf0,
    // guildmanager.cpp:940/971), and the guild window then draws no house page (UIGuildDialog, uiguilddialog.cpp:2455).
    // With the feature off only a forged request reaches the World server's house rank or theme.
    public const string HouseFeature = "GuildHouse01";

    // The guild window's event register and withdraw buttons are disabled with GuildMinigame01 off
    // (UIGuildDialog::UpdateEventButtons, uiguilddialog.cpp:3125), and they are the only senders of 115 and 116.
    public const string VsGameFeature = "GuildMinigame01";

    // CGuildManager::RequestPvpHistoryAndSeason (guildmanager.cpp:1144): sent when the guild PvP tab opens,
    // with the end time (fb8) of the newest match the client holds; the client adds the rows it gets, so only
    // the guild's matches after that time are sent.
    private void HandlePvpHistory(GameSession session, IByteReader packet) {
        long lastTime = packet.ReadLong();
        if (!session.ServerTableMetadata.FeatureTable.IsOn(PvpFeature)) {
            return;
        }
        Guild? guild = session.Guild.Guild;
        if (guild == null) {
            return; // Not in a guild.
        }

        session.Send(GuildPacket.PvpHistory(guild.Pvp.History.Where(match => match.Time > lastTime).ToList()));
    }

    // CGuildManager::RequestPvpHistoryAndSeason (guildmanager.cpp:1152): no body; sent once per login, after
    // the history request. Until the answer comes the client does not draw the season part of the tab.
    private void HandlePvpSeason(GameSession session) {
        if (!session.ServerTableMetadata.FeatureTable.IsOn(PvpFeature)) {
            return;
        }
        Guild? guild = session.Guild.Guild;
        if (guild == null) {
            return; // Not in a guild.
        }

        session.Send(GuildPacket.PvpSeason(guild.Pvp.Seasons.ToList()));
    }

    // CGuildManager::SendGuildMode82: the guild to ask, sent only by a player without a guild. The reply makes
    // the client print the "applied" line and ask for its own request list (86).
    private void HandleSendApplication(GameSession session, IByteReader packet) {
        long guildId = packet.ReadLong();
        if (session.Guild.Guild != null) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_has_guild));
            return;
        }
        if (guildId <= 0) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_null_guild));
            return;
        }

        try {
            GuildResponse response = World.Guild(new GuildRequest {
                RequestorId = session.CharacterId,
                Apply = new GuildRequest.Types.Apply { GuildId = guildId },
            });
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.SendApplication(response.ApplicationId, response.GuildName));
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to send guild application");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    // CGuildManager::SendGuildMode83: one id of the request to take back (see GuildRules.FindOwnApplication),
    // sent only by a player without a guild. The reply prints the "cancelled" line and the client asks for 86.
    private void HandleCancelApplication(GameSession session, IByteReader packet) {
        long id = packet.ReadLong();
        if (session.Guild.Guild != null || id <= 0) {
            session.Send(GuildPacket.Error(GuildError.s_guild_search_null_join_guild_request));
            return;
        }

        try {
            GuildResponse response = World.Guild(new GuildRequest {
                RequestorId = session.CharacterId,
                CancelApplication = new GuildRequest.Types.CancelApplication { Id = id },
            });
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.CancelApplication(response.GuildId, response.GuildName));
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to cancel guild application");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    // CGuildManager::SendGuildMode84: one id of the accept page row and accept or reject. The page hands the
    // script both the request id ("requestSn") and the character id ("charSn", uiguilddialog.cpp:2032-2036);
    // the script passes back the request id (a live accept matched against the character id found no row), so
    // the World matches the id against the guild's request ids only (GuildRules.FindGuildApplication). The sender needs the invite right, as for
    // the list (85).
    private void HandleRespondApplication(GameSession session, IByteReader packet) {
        long id = packet.ReadLong();
        bool accepted = packet.ReadBool();
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }
        if (!session.Guild.HasPermission(session.CharacterId, GuildPermission.InviteMembers)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_no_authority));
            return;
        }

        try {
            GuildResponse response = World.Guild(new GuildRequest {
                RequestorId = session.CharacterId,
                RespondApplication = new GuildRequest.Types.RespondApplication {
                    GuildId = session.Guild.Id,
                    Id = id,
                    Accepted = accepted,
                },
            });
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            // OnPacketJoinRequestAnswer reads the id only to show the line when it is above 0.
            session.Send(GuildPacket.RespondApplication(id, response.ApplicantName, accepted));
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to respond to guild application");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    // CGuildManager::SendGuildMode85: no body. A member with the invite right asks for the requests sent to
    // the guild; the client pages them by 7.
    private void HandleListApplications(GameSession session) {
        Guild? guild = session.Guild.Guild;
        if (guild == null || !session.Guild.HasPermission(session.CharacterId, GuildPermission.InviteMembers)) {
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        var applications = new List<GuildApplication>();
        foreach (GuildApplicationRow row in db.GetGuildApplications(guild.Id)) {
            if (!session.PlayerInfo.GetOrFetch(row.ApplicantId, out PlayerInfo? info)) {
                continue;
            }
            applications.Add(new GuildApplication {
                Id = row.Id,
                Guild = guild,
                Applicant = info,
                CreationTime = row.CreationTime,
            });
        }

        session.Send(GuildPacket.ListApplications(applications));
    }

    // CGuildManager::SendGuildMode86: no body. A player without a guild asks for the requests they sent.
    private void HandleListAppliedGuilds(GameSession session) {
        if (session.Guild.Guild != null || !session.PlayerInfo.GetOrFetch(session.CharacterId, out PlayerInfo? self)) {
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        var applications = new List<(GuildApplication, int)>();
        foreach (GuildApplicationRow row in db.GetGuildApplicationsOf(session.CharacterId)) {
            Guild? guild = db.GetGuild(row.GuildId);
            if (guild == null) {
                continue;
            }
            applications.Add((new GuildApplication {
                Id = row.Id,
                Guild = guild,
                Applicant = self,
                CreationTime = row.CreationTime,
            }, db.GetGuildMemberCount(row.GuildId)));
        }

        session.Send(GuildPacket.ListAppliedGuilds(applications));
    }

    // CGuildManager::SendGuildMode87 (CGuildJoinRequestSchCond): the focus bits, all 31 when none is ticked,
    // then an int the client always sets to 1. Sent only by a player without a guild.
    private void HandleSearchGuilds(GameSession session, IByteReader packet) {
        int focus = packet.ReadInt();
        packet.ReadInt(); // 1
        if (session.Guild.Guild != null || !GuildRules.IsSearchFocus(focus)) {
            return;
        }

        SendSearchResult(session, focus == GuildRules.SearchAnyFocus ? 0 : focus, string.Empty);
    }

    // CGuildManager::SendGuildMode88: a name of 2 characters or more, from a player without a guild.
    private void HandleSearchGuildName(GameSession session, IByteReader packet) {
        string guildName = packet.ReadUnicodeString();
        if (session.Guild.Guild != null || !GuildRules.IsSearchName(guildName)) {
            return;
        }

        SendSearchResult(session, 0, guildName);
    }

    private void SendSearchResult(GameSession session, int focusMask, string name) {
        using GameStorage.Request db = session.GameStorage.Context();
        IList<GuildSearchEntry> found = db.SearchGuilds(focusMask, name, GuildRules.MaxSearchResults);
        session.Send(GuildPacket.ListGuilds(found.Select(entry => (entry, CapacityAt(entry.Experience))).ToList()));
    }

    // The capacity of the guild level the experience gives.
    private int CapacityAt(int experience) {
        return GuildRules.PropertyAt(TableMetadata.GuildTable.Properties, experience)?.Capacity ?? GuildRules.DefaultCapacity;
    }

    // CGuildManager::FUN_1413b8fe0: the id of the guild skill the master uses. The World server checks and
    // pays; every member gets the new fund (51) and the skill (54), the master the answer (90).
    private void HandleUseBuff(GameSession session, IByteReader packet) {
        int buffId = packet.ReadInt();
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        try {
            GuildResponse response = World.Guild(new GuildRequest {
                RequestorId = session.CharacterId,
                UseBuff = new GuildRequest.Types.UseBuff {
                    GuildId = session.Guild.Id,
                    BuffId = buffId,
                },
            });
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.UseBuff(buffId));
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to use guild skill");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    // CGuildManager::FUN_1413b96e0: the id of the personal guild skill the member buys with meso. The answer
    // (91) makes the client mark the effect as bought.
    private void HandleUsePersonalBuff(GameSession session, IByteReader packet) {
        int buffId = packet.ReadInt();
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        GuildError error = session.Guild.UsePersonalBuff(buffId);
        if (error != GuildError.none) {
            session.Send(GuildPacket.Error(error));
        }
    }

    // CGuildManager::FUN_1413b9ac0: the id of the guild skill the master raises by one level. The World
    // server checks and pays; every member gets the new fund (51) and the skill (55).
    private void HandleUpgradeBuff(GameSession session, IByteReader packet) {
        int buffId = packet.ReadInt();
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        try {
            GuildResponse response = World.Guild(new GuildRequest {
                RequestorId = session.CharacterId,
                UpgradeBuff = new GuildRequest.Types.UpgradeBuff {
                    GuildId = session.Guild.Id,
                    BuffId = buffId,
                },
            });
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
            }
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to upgrade guild skill");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    // CGuildManager::FUN_1413ba080 (guildmanager.cpp:857): the id of the guild event a member with the mini
    // game right opens. The World server checks and keeps the time; every member gets the event (56), the
    // sender the answer (99).
    private void HandleStartArcade(GameSession session, IByteReader packet) {
        int eventId = packet.ReadInt();
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        try {
            GuildResponse response = World.Guild(new GuildRequest {
                RequestorId = session.CharacterId,
                OpenEvent = new GuildRequest.Types.OpenEvent {
                    GuildId = session.Guild.Id,
                    EventId = eventId,
                },
            });
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
                return;
            }

            session.Send(GuildPacket.OpenEvent(eventId));
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to open guild event");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    // CGuildManager::SendGuildMode100 (guildmanager.cpp:881): the id of an open guild event the member
    // enters. The client reads no answer; the member goes to the event's map, in the guild's own copy of
    // it, as with the guild house.
    private void HandleEnterArcade(GameSession session, IByteReader packet) {
        int eventId = packet.ReadInt();
        Guild? guild = session.Guild.Guild;
        if (guild == null || session.Field == null) {
            return; // Not in a guild.
        }

        GuildTable.Event? row = null;
        TableMetadata.GuildTable.Events?.TryGetValue(eventId, out row);
        int openTime = guild.EventOpenTime(eventId);
        if (!GuildRules.CanEnterEvent(row?.MapId ?? 0, openTime, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), session.Field.MapId)) {
            return;
        }

        session.Migrate(row!.MapId, guild.Id);
    }

    // CGuildManager::FUN_1413ba820: the body is the theme chosen for the next house level, not the level;
    // the level is always the guild's own plus 1. The World server checks, pays and saves; every member
    // gets the new fund (51) and the house (57).
    private void HandleUpgradeHouseRank(GameSession session, IByteReader packet) {
        int theme = packet.ReadInt();
        if (!session.ServerTableMetadata.FeatureTable.IsOn(HouseFeature)) {
            return;
        }
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        try {
            GuildResponse response = World.Guild(new GuildRequest {
                RequestorId = session.CharacterId,
                UpgradeHouse = new GuildRequest.Types.UpgradeHouse {
                    GuildId = session.Guild.Id,
                    Theme = theme,
                },
            });
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
            }
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to upgrade guild house");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    // CGuildManager::FUN_1413babf0: the new theme of the house at its level. The World server checks, pays
    // and saves; every member gets the new fund (51) and the house (57).
    private void HandleUpgradeHouseTheme(GameSession session, IByteReader packet) {
        int theme = packet.ReadInt();
        if (!session.ServerTableMetadata.FeatureTable.IsOn(HouseFeature)) {
            return;
        }
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        try {
            GuildResponse response = World.Guild(new GuildRequest {
                RequestorId = session.CharacterId,
                ChangeHouseTheme = new GuildRequest.Types.ChangeHouseTheme {
                    GuildId = session.Guild.Id,
                    Theme = theme,
                },
            });
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
            }
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to change guild house theme");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    private void HandleEnterHouse(GameSession session) {
        if (session.Guild.Guild is null) {
            return;
        }
        TableMetadata.GuildTable.Houses.TryGetValue(session.Guild.Guild.HouseRank, out IReadOnlyDictionary<int, GuildTable.House>? houseRank);

        if (houseRank is null) {
            return;
        }

        houseRank.TryGetValue(session.Guild.Guild.HouseTheme, out GuildTable.House? house);

        if (house is null) {
            return;
        }
        if (session.Field == null) {
            return;
        }
        MapMetadataProperty property = session.Field.Metadata.Property;
        if (!GuildRules.CanGoToGuildField(session.Player.IsDead, session.Field.MapId, house.MapId,
                property.HomeReturnable, property.Type == MapType.Home)) {
            return;
        }
        // The client sends the entry only out of its battle stance (guildmanager.cpp:911, its own notice 0x27a).
        if (session.Player.ShowsBattleStance(Environment.TickCount64)) {
            return;
        }

        session.Migrate(house.MapId, session.Guild.Id);
    }

    // Guild 109 (CGuildManager::FUN_1413bb490, guildmanager.cpp:1046): an item of the guild storage for a
    // member. Body: the item (ItemEntity::Write, commonstruct_wa.cpp:84: int id, short rank, int count,
    // 4 bools), then the receiver's name. The World checks and takes the stored item and mails it (the
    // constant guildStorageItemMail); the answer is the result byte with the receiver's name on success
    // (OnPacketStorageGiftResult, :2963).
    private void HandleSendGift(GameSession session, IByteReader packet) {
        var gift = packet.Read<RewardItem>();
        string playerName = packet.ReadUnicodeString();
        if (session.Guild.Guild == null) {
            return; // The client's reader drops 109 outside a guild.
        }

        GuildError error = session.Guild.StorageGift(gift, playerName, out string receiver);
        session.Send(GuildPacket.StorageGift(error, receiver));
    }

    // CGuildManager::SendGuildMode112: sent once when the storage log is opened, with no body; the client
    // asks again until it gets an answer. The log is read from the stored guild row, where the World writes it.
    private void HandleUpdateGiftLog(GameSession session) {
        Guild? guild = session.Guild.Guild;
        if (guild == null) {
            return; // Not in a guild.
        }

        using GameStorage.Request db = session.GameStorage.Context();
        Guild? stored = db.GetGuild(guild.Id);
        session.Send(GuildPacket.StorageHistory(stored?.StorageLogSnapshot() ?? []));
    }

    // CGuildManager::FUN_1413b8540: the count of donations. One donation costs the guildDonateMeso constant
    // and adds as much to the guild fund. The reply (113) carries the member's count of today and the time.
    private void HandleDonate(GameSession session, IByteReader packet) {
        int count = packet.ReadInt();
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }
        GuildMember? self = session.Guild.GetMember(session.CharacterId);
        if (self == null || count <= 0) {
            return;
        }
        if (count > session.Guild.Properties.DonateMax) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
            return;
        }

        long cost = (long) Constants.guildDonateMeso * count;
        // Order: the meso is taken first (checked and taken in one step) and stored before World is asked, with a row
        // that says it waits for its fund (GuildPrice, kind GuildDonation). World's save of the fund removes the row,
        // and a give-back removes it with the meso it returns, so only one of the two happens: also when World's answer
        // is lost, or a server stops in between. A donation that still waits is settled first: there is one row.
        if (!GuildPrice.GiveBack(session, kind: PendingItemKind.GuildDonation)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
            return;
        }
        if (cost <= 0 || !session.Currency.TryTakeMeso(cost)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_no_money));
            return;
        }
        if (!GuildPrice.Take(session, cost, PendingItemKind.GuildDonation)) {
            session.Currency.NotifyMeso();
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
            return;
        }
        GuildResponse response;
        try {
            response = World.Guild(new GuildRequest {
                RequestorId = session.CharacterId,
                Donate = new GuildRequest.Types.Donate {
                    GuildId = session.Guild.Id,
                    Count = count,
                    Fund = cost,
                },
            });
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to donate {Cost} meso of character {CharacterId} to the guild", cost, session.CharacterId);
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
            if (ex.StatusCode == StatusCode.DeadlineExceeded) {
                // World may still be saving the fund.
                GuildPrice.GiveBackSoon(session, PendingItemKind.GuildDonation);
            } else {
                GuildPrice.GiveBack(session, kind: PendingItemKind.GuildDonation);
            }
            return;
        }
        var error = (GuildError) response.Error;
        if (error != GuildError.none) {
            GuildPrice.GiveBack(session, kind: PendingItemKind.GuildDonation);
            session.Send(GuildPacket.Error(error));
            return;
        }
        GuildPrice.Paid(session, PendingItemKind.GuildDonation);

        self.DailyDonationCount = response.DonationCount;
        self.DonationTime = response.DonationTime;
        session.Send(GuildPacket.Donated(self));
        // Each donation of the count counts for guild_donate.
        session.ConditionUpdate(ConditionType.guild_donate, counter: count);
        // A donation rewards the donor with exp (s_guild_ui_donate_popup: "mesos are added to your guild funds and
        // you are rewarded with experience"): the guild level's donationUserExpFactor times the guild user exp row,
        // per donation, as the check-in's checkInUserExpFactor; and donateGuildCoin guild coins per donation.
        session.Exp.AddExp(ExpType.guildUserExp, session.Guild.Properties.DonatePlayerExpRate * count);
        GiveGuildCoin(session, (long) session.Guild.Properties.DonateCoin * count, "donation");
    }

    // CGuildManager::FUN_1413bb000: the kind of guild NPC the master raises by one level. The World server
    // checks, pays and saves; every member gets the new fund (51) and the NPC (59).
    private void HandleUpgradeNpc(GameSession session, IByteReader packet) {
        int type = packet.ReadInt();
        if (session.Guild.Guild == null) {
            return; // Not in a guild.
        }

        try {
            GuildResponse response = World.Guild(new GuildRequest {
                RequestorId = session.CharacterId,
                UpgradeNpc = new GuildRequest.Types.UpgradeNpc {
                    GuildId = session.Guild.Id,
                    Type = type,
                },
            });
            var error = (GuildError) response.Error;
            if (error != GuildError.none) {
                session.Send(GuildPacket.Error(error));
            }
        } catch (RpcException ex) {
            Logger.Error(ex, "Failed to upgrade guild NPC");
            session.Send(GuildPacket.Error(GuildError.s_guild_err_unknown));
        }
    }

    // Guild 115 (CGuildManager::SendGuildMode115, guildmanager.cpp:1425): no body; the guild asks for a ticket of
    // the guild vs game. The client tests the mini game right (0x400) itself and asks only without a ticket or an open
    // game. The World takes the ticket while a GuildVsGameOpen event is on and tells the members (118); two tickets
    // make a match (World GuildVsGameLookup), whose members get the entry prompt (119).
    private void HandleCreateGuildEvent(GameSession session) {
        if (session.Guild.Guild == null || !session.ServerTableMetadata.FeatureTable.IsOn(VsGameFeature)) {
            return;
        }

        bool hasRight = session.Guild.HasPermission(session.CharacterId, GuildPermission.StartMiniGame);
        GuildError error = GuildRules.CheckVsGameRegister(hasRight, isVsGameTime: session.FindEvent(GameEventType.GuildVsGameOpen).Count > 0);
        if (error == GuildError.none) {
            error = VsGameRequest(session, new GuildRequest {
                RequestorId = session.CharacterId,
                VsGameRegister = new GuildRequest.Types.VsGameRegister { GuildId = session.Guild.Id },
            })?.Error is { } code ? (GuildError) code : GuildError.s_guild_err_unknown;
        }
        if (error != GuildError.none) {
            session.Send(GuildPacket.Error(error));
        }
    }

    // Guild 116 (CGuildManager::SendGuildMode116, guildmanager.cpp:1444): no body; the guild's ticket is withdrawn.
    // The World tells the members (118 false); a guild already matched or without a ticket gets 118 false without a
    // line.
    private void HandleStartGuildEvent(GameSession session) {
        if (session.Guild.Guild == null || !session.ServerTableMetadata.FeatureTable.IsOn(VsGameFeature)) {
            return;
        }
        if (!session.Guild.HasPermission(session.CharacterId, GuildPermission.StartMiniGame)) {
            session.Send(GuildPacket.Error(GuildError.s_guild_err_no_authority));
            return;
        }

        GuildResponse? response = VsGameRequest(session, new GuildRequest {
            RequestorId = session.CharacterId,
            VsGameUnregister = new GuildRequest.Types.VsGameUnregister { GuildId = session.Guild.Id },
        });
        if (response == null || response.Error != (int) GuildError.none) {
            session.Send(GuildPacket.VsGameTicket(registered: false, notify: false));
        }
    }

    // Guild 120 (CGuildManager::SendGuildMode120, guildmanager.cpp:3386): no body; the member takes the entry
    // prompt of 119 (FUN_1413c45e0, :2679). The member moves into the match field the World names; a match that is
    // gone clears the client's open game (119 with the id 0 shows no prompt).
    private void HandleJoinGuildEvent(GameSession session) {
        if (session.Guild.Guild == null) {
            return;
        }
        if (session.Field?.GuildVsGame is { MatchId: > 0 }) {
            return;
        }
        // Where the player is, and whether it is dead, is not checked: the client's entry prompt (FUN_1413c45e0)
        // and its Enter button (SendGuildMode120, guildmanager.cpp:3386-3396) send 120 from anywhere, dead or in a
        // dungeon or a room, and the move leaves that field as any other move does.
        GuildResponse? response = VsGameRequest(session, new GuildRequest {
            RequestorId = session.CharacterId,
            VsGameJoin = new GuildRequest.Types.VsGameJoin { GuildId = session.Guild.Id },
        });
        if (response == null || response.Error != (int) GuildError.none) {
            session.Send(GuildPacket.VsGameOpen(0));
            return;
        }
        PvpHandler.MoveToMatch(session, new PvpResponse { Channel = response.Channel, MapId = response.MapId, RoomId = response.RoomId },
            GuildPacket.VsGameOpen(0));
    }

    private GuildResponse? VsGameRequest(GameSession session, GuildRequest request) {
        try {
            return World.Guild(request);
        } catch (RpcException ex) {
            Logger.Error(ex, "Guild vs game request {Request} failed", request.GuildCase);
            return null;
        }
    }
}
