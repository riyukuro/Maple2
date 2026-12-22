using System.Text.Json;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Server.Channel.Service;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Service;

public partial class ChannelService {
    public override Task<GuildResponse> Guild(GuildRequest request, ServerCallContext context) {
        switch (request.GuildCase) {
            case GuildRequest.GuildOneofCase.Invite:
                return Task.FromResult(GuildInvite(request.GuildId, request.ReceiverIds, request.Invite));
            case GuildRequest.GuildOneofCase.InviteReply:
                return Task.FromResult(GuildInviteReply(request.ReceiverIds, request.InviteReply));
            case GuildRequest.GuildOneofCase.AddMember:
                return Task.FromResult(AddGuildMember(request.GuildId, request.ReceiverIds, request.AddMember));
            case GuildRequest.GuildOneofCase.RemoveMember:
                return Task.FromResult(RemoveGuildMember(request.ReceiverIds, request.RemoveMember));
            case GuildRequest.GuildOneofCase.UpdateMember:
                return Task.FromResult(UpdateGuildMember(request.ReceiverIds, request.UpdateMember));
            case GuildRequest.GuildOneofCase.UpdateContribution:
                return Task.FromResult(UpdateGuildContribution(request.ReceiverIds, request.UpdateContribution));
            case GuildRequest.GuildOneofCase.UpdateLeader:
                return Task.FromResult(UpdateGuildLeader(request.ReceiverIds, request.UpdateLeader));
            case GuildRequest.GuildOneofCase.UpdateNotice:
                return Task.FromResult(UpdateGuildNotice(request.ReceiverIds, request.UpdateNotice));
            case GuildRequest.GuildOneofCase.UpdateEmblem:
                return Task.FromResult(UpdateGuildEmblem(request.ReceiverIds, request.UpdateEmblem));
            case GuildRequest.GuildOneofCase.Rename:
                return Task.FromResult(RenameGuild(request.ReceiverIds, request.Rename));
            case GuildRequest.GuildOneofCase.UpdatePoster:
                return Task.FromResult(UpdateGuildPoster(request.ReceiverIds, request.UpdatePoster));
            case GuildRequest.GuildOneofCase.UpdateRank:
                return Task.FromResult(UpdateGuildRank(request.ReceiverIds, request.UpdateRank));
            case GuildRequest.GuildOneofCase.UpdateFocus:
                return Task.FromResult(UpdateGuildFocus(request.ReceiverIds, request.UpdateFocus));
            case GuildRequest.GuildOneofCase.ApplicationAdded:
                return Task.FromResult(GuildApplicationAdded(request.ReceiverIds, request.ApplicationAdded));
            case GuildRequest.GuildOneofCase.ApplicationRemoved:
                return Task.FromResult(GuildApplicationRemoved(request.ReceiverIds, request.ApplicationRemoved));
            case GuildRequest.GuildOneofCase.ApplicationAnswered:
                return Task.FromResult(GuildApplicationAnswered(request.ReceiverIds, request.ApplicationAnswered));
            case GuildRequest.GuildOneofCase.UpgradeNpc:
                return Task.FromResult(UpgradeGuildNpc(request.ReceiverIds, request.UpgradeNpc));
            case GuildRequest.GuildOneofCase.UpdateHouse:
                return Task.FromResult(UpdateGuildHouse(request.ReceiverIds, request.UpdateHouse));
            case GuildRequest.GuildOneofCase.UseBuff:
                return Task.FromResult(UseGuildBuff(request.ReceiverIds, request.UseBuff));
            case GuildRequest.GuildOneofCase.OpenEvent:
                return Task.FromResult(OpenGuildEvent(request.ReceiverIds, request.OpenEvent));
            case GuildRequest.GuildOneofCase.Recall:
                return Task.FromResult(RecallGuild(request.GuildId, request.ReceiverIds, request.Recall));
            case GuildRequest.GuildOneofCase.UpgradeBuff:
                return Task.FromResult(UpgradeGuildBuff(request.ReceiverIds, request.UpgradeBuff));
            case GuildRequest.GuildOneofCase.TrophyNotice:
                return Task.FromResult(GuildTrophyNotice(request.ReceiverIds, request.TrophyNotice));
            case GuildRequest.GuildOneofCase.MemberRaid:
                return Task.FromResult(GuildMemberRaid(request.ReceiverIds, request.MemberRaid));
            case GuildRequest.GuildOneofCase.VsGameTicket:
                return Task.FromResult(GuildVsGameNotice(request.GuildId, request.ReceiverIds,
                    GuildPacket.VsGameTicket(request.VsGameTicket.Registered, request.VsGameTicket.Notify)));
            case GuildRequest.GuildOneofCase.VsGameOpen:
                return Task.FromResult(GuildVsGameNotice(request.GuildId, request.ReceiverIds, GuildPacket.VsGameOpen(request.VsGameOpen.GameId)));
            case GuildRequest.GuildOneofCase.VsGameCanceled:
                return Task.FromResult(GuildVsGameNotice(request.GuildId, request.ReceiverIds, GuildPacket.VsGameMatchCanceled()));
            case GuildRequest.GuildOneofCase.PvpState:
            case GuildRequest.GuildOneofCase.PvpMatched:
            case GuildRequest.GuildOneofCase.PvpRating:
                return Task.FromResult(GuildPvpNotice(request.GuildId, request.ReceiverIds, request));
            case GuildRequest.GuildOneofCase.UpdateStorage:
                return Task.FromResult(UpdateGuildStorage(request.GuildId, request.ReceiverIds, request.UpdateStorage));
            case GuildRequest.GuildOneofCase.ApplicationResult:
                return Task.FromResult(GuildApplicationResult(request.GuildId, request.ReceiverIds, request.ApplicationResult));
            default:
                return Task.FromResult(new GuildResponse { Error = (int) GuildError.s_guild_err_none });
        }
    }

    // The guild vs game's notices (World GuildVsGameLookup): Guild 118, 119 or 117 to the guild's members here.
    private GuildResponse GuildVsGameNotice(long guildId, IEnumerable<long> receiverIds, Maple2.PacketLib.Tools.ByteWriter packet) {
        foreach (long characterId in receiverIds) {
            if (TryGetTold(characterId, told => told.Guild, out GameSession? session) && session.Guild.Id == guildId) {
                session.Send(packet);
            }
        }
        return new GuildResponse();
    }

    // The guild championship's notices (World GuildPvpLookup, GuildManager.EndPvp) to the guild's members here; the
    // session's guild copy keeps the state and the record (the guild page, Guild 0x4a/0x4b).
    private GuildResponse GuildPvpNotice(long guildId, IEnumerable<long> receiverIds, GuildRequest request) {
        GuildPvp? pvp = request.GuildCase == GuildRequest.GuildOneofCase.PvpRating
            ? JsonSerializer.Deserialize<GuildPvp>(request.PvpRating.Pvp)
            : null;
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session) || session.Guild.Id != guildId || session.Guild.Guild == null) {
                continue;
            }
            Guild guild = session.Guild.Guild;
            switch (request.GuildCase) {
                case GuildRequest.GuildOneofCase.PvpState:
                    if (request.PvpState.Line == 0x2b) {
                        session.Send(GuildPacket.PvpRegistered(request.PvpState.Name));
                    } else if (request.PvpState.Line == 0x2c) {
                        session.Send(GuildPacket.PvpUnregistered(request.PvpState.Name));
                    }
                    guild.PvpState = (GuildPvpState) request.PvpState.State;
                    session.Send(GuildPacket.PvpState(guild.PvpState));
                    break;
                case GuildRequest.GuildOneofCase.PvpMatched:
                    session.Send(GuildPacket.PvpMatched(request.PvpMatched.Matched));
                    break;
                case GuildRequest.GuildOneofCase.PvpRating when pvp != null:
                    // A copy per session: the history and seasons are read by the session's own handlers.
                    List<GuildMember> changed = GuildPvp.ApplyMemberCounts(guild, pvp.SeasonId,
                        request.PvpRating.Counts.Select(count => (count.CharacterId, count.Season, count.Total)));
                    guild.Pvp = pvp.Clone();
                    session.Send(GuildPacket.PvpRating(pvp.Score, pvp.Wins, pvp.Losses));
                    session.Send(GuildPacket.PvpResult(request.PvpRating.Won, request.PvpRating.Opponent));
                    if (changed.Count > 0) {
                        session.Send(GuildPacket.PvpMemberCounts(changed));
                    }
                    break;
            }
        }
        return new GuildResponse();
    }

    private GuildResponse GuildInvite(long guildId, IEnumerable<long> receiverIds, GuildRequest.Types.Invite invite) {
        // There really should only be 1 receiver here, but whatever.
        foreach (long receiverId in receiverIds) {
            // Gone from this channel (logged out on the way): not found (10), as for an offline player.
            if (!TryGetTold(receiverId, told => told.Guild, out GameSession? session)) {
                return new GuildResponse { Error = (int) GuildError.s_guild_err_null_user };
            }
            if (session.Buddy.IsBlocked(invite.SenderId)) {
                return new GuildResponse { Error = (int) GuildError.s_guild_err_blocked };
            }
            if (session.Guild.Guild != null) {
                return new GuildResponse { Error = (int) GuildError.s_guild_err_has_guild };
            }

            var guildInvite = new GuildInvite {
                GuildId = guildId,
                GuildName = invite.GuildName,
                SenderName = invite.SenderName,
                ReceiverName = session.PlayerName,
            };
            session.Send(GuildPacket.InviteInfo(guildInvite));
        }

        return new GuildResponse();
    }

    private GuildResponse GuildInviteReply(IEnumerable<long> receiverIds, GuildRequest.Types.InviteReply reply) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Send(GuildPacket.NotifyInvite(reply.Name, (GuildInvite.Response) reply.Reply));
        }

        return new GuildResponse();
    }

    private GuildResponse AddGuildMember(long guildId, IEnumerable<long> receiverIds, GuildRequest.Types.AddMember add) {
        if (!playerInfos.GetOrFetch(add.CharacterId, out PlayerInfo? info)) {
            return new GuildResponse { Error = (int) GuildError.s_guild_err_fail_addmember };
        }

        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            // Intentionally create a separate GuildMember instance for each session.
            session.Guild.AddMember(add.RequestorName, new GuildMember {
                GuildId = guildId,
                Info = info.Clone(),
                Rank = (byte) add.Rank,
                JoinTime = add.JoinTime,
            }, invited: !add.ByApplication);
        }

        return new GuildResponse();
    }

    private GuildResponse RemoveGuildMember(IEnumerable<long> receiverIds, GuildRequest.Types.RemoveMember remove) {
        bool memberTold = false;
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            if (characterId == remove.CharacterId) {
                session.Send(GuildPacket.NotifyExpel(remove.RequestorName));
                session.Guild.RemoveGuild();
                memberTold = true;
            } else {
                session.Guild.RemoveMember(remove.CharacterId, remove.RequestorName);
            }
        }

        return new GuildResponse { MemberTold = memberTold };
    }

    private GuildResponse UpdateGuildMember(IEnumerable<long> receiverIds, GuildRequest.Types.UpdateMember update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            if (update.HasRank) {
                session.Guild.UpdateMemberRank(update.RequestorId, update.CharacterId, (byte) update.Rank);
            }
            if (update.HasMessage) {
                session.Guild.UpdateMemberMessage(update.CharacterId, update.Message);
            }
            if (update.HasContribution || update.HasCheckInTime) {
                session.Guild.UpdateMemberContribution(update.CharacterId, update.CheckInTime, update.Contribution);
            }
        }

        return new GuildResponse();
    }

    private GuildResponse UpdateGuildContribution(IEnumerable<long> receiverIds, GuildRequest.Types.UpdateContribution guild) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Guild.UpdateGuildExpFunds(guild.ContributorId, guild.GuildExp, guild.GuildFund);
        }

        return new GuildResponse();
    }

    // A storage change World stored (a guild-fund product put in, a gift given): the amount left and Guild 110.
    private GuildResponse UpdateGuildStorage(long guildId, IEnumerable<long> receiverIds, GuildRequest.Types.UpdateStorage update) {
        var item = new RewardItem(update.ItemId, (short) update.Rarity, update.Amount);
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session) || session.Guild.Guild is not { } guild || guild.Id != guildId) {
                continue;
            }

            guild.SetStored(item.ItemId, item.Rarity, item.Amount);
            session.Send(GuildPacket.StorageItem(item));
        }

        return new GuildResponse();
    }

    private GuildResponse UpdateGuildLeader(IEnumerable<long> receiverIds, GuildRequest.Types.UpdateLeader update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Guild.UpdateLeader(update.OldLeaderId, update.NewLeaderId);
        }

        return new GuildResponse();
    }

    private GuildResponse UseGuildBuff(IEnumerable<long> receiverIds, GuildRequest.Types.UseBuff update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            // The guild's skill list is the field thread's (its handlers read and iterate it), so it is replaced there.
            GameSession member = session;
            member.RunAsPlayer(() => member.Guild.UseBuff(update.RequestorName, new GuildBuff(update.Id, update.Level, update.UseTime),
                update.EffectId, (short) update.EffectLevel, update.Duration));
        }

        return new GuildResponse();
    }

    private GuildResponse OpenGuildEvent(IEnumerable<long> receiverIds, GuildRequest.Types.OpenEvent update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Guild.OpenEvent(update.RequestorName, new GuildEvent(update.Id, update.Time));
        }

        return new GuildResponse();
    }

    // The guild recall: stored for the answer (RecallScrollHandler) and shown as RecallScroll type 1.
    private GuildResponse RecallGuild(long guildId, IEnumerable<long> receiverIds, GuildRequest.Types.Recall recall) {
        foreach (long characterId in receiverIds) {
            if (characterId == recall.CharacterId || !TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }
            if (session.Guild.Id != guildId) {
                continue;
            }

            session.OfferRecall(RecallScrollType.Guild, new PendingRecall(recall.CharacterId, recall.Name, recall.MapId, recall.EndTime));
        }

        return new GuildResponse();
    }

    private GuildResponse UpgradeGuildBuff(IEnumerable<long> receiverIds, GuildRequest.Types.UpgradeBuff update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            // On the field thread, beside the handlers that read the guild's skill list.
            GameSession member = session;
            member.RunAsPlayer(() => member.Guild.UpgradeBuff(update.RequestorName, new GuildBuff(update.Id, update.Level, update.ExpiryTime)));
        }

        return new GuildResponse();
    }

    private GuildResponse UpgradeGuildNpc(IEnumerable<long> receiverIds, GuildRequest.Types.UpgradeNpc update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            // On the field thread: an Add here while a handler iterates the NPC list (NpcLevel) threw there.
            GameSession member = session;
            member.RunAsPlayer(() => member.Guild.UpgradeNpc(update.RequestorName, new GuildNpc((GuildNpcType) update.Type, update.Level)));
        }

        return new GuildResponse();
    }

    private GuildResponse UpdateGuildHouse(IEnumerable<long> receiverIds, GuildRequest.Types.UpdateHouse update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Guild.UpdateHouse(update.RequestorName, update.Rank, update.Theme);
        }

        return new GuildResponse();
    }

    private GuildResponse GuildTrophyNotice(IEnumerable<long> receiverIds, GuildRequest.Types.TrophyNotice notice) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Send(GuildPacket.Achievement(notice.Name, notice.TrophyId, notice.Grade, notice.LastGrade));
        }

        return new GuildResponse();
    }

    private GuildResponse GuildMemberRaid(IEnumerable<long> receiverIds, GuildRequest.Types.MemberRaid raid) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Guild.UpdateMemberRaid(raid.Name, raid.RaidId, raid.Value);
        }

        return new GuildResponse();
    }

    private GuildResponse UpdateGuildNotice(IEnumerable<long> receiverIds, GuildRequest.Types.UpdateNotice update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Guild.UpdateNotice(update.RequestorName, update.Message);
        }

        return new GuildResponse();
    }

    private GuildResponse UpdateGuildRank(IEnumerable<long> receiverIds, GuildRequest.Types.UpdateRank update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Guild.UpdateRank(update.RequestorName, update.RankId, update.Name, (GuildPermission) update.Permission);
        }

        return new GuildResponse();
    }

    private GuildResponse UpdateGuildFocus(IEnumerable<long> receiverIds, GuildRequest.Types.UpdateFocus update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Guild.UpdateFocus(update.RequestorName, update.Listed, (GuildFocus) update.Focus);
        }

        return new GuildResponse();
    }

    // Guild 45 (CGuildManager::OnPacketJoinRequestReceived): a new row in the join request list of the members
    // who may answer it.
    private GuildResponse GuildApplicationAdded(IEnumerable<long> receiverIds, GuildRequest.Types.ApplicationAdded added) {
        if (!playerInfos.GetOrFetch(added.ApplicantId, out PlayerInfo? info)) {
            return new GuildResponse { Error = (int) GuildError.s_guild_err_null_user };
        }

        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session) || session.Guild.Guild == null) {
                continue;
            }

            session.Send(GuildPacket.ReceiveApplication(new GuildApplication {
                Id = added.ApplicationId,
                Guild = session.Guild.Guild,
                Applicant = info,
                CreationTime = added.CreationTime,
            }));
        }

        return new GuildResponse();
    }

    // Guild 46: the row leaves the list.
    private GuildResponse GuildApplicationRemoved(IEnumerable<long> receiverIds, GuildRequest.Types.ApplicationRemoved removed) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Send(GuildPacket.WithdrawApplication(removed.ApplicationId));
        }

        return new GuildResponse();
    }

    // Guild 47: the row leaves the list and the chat names who answered whom.
    private GuildResponse GuildApplicationAnswered(IEnumerable<long> receiverIds, GuildRequest.Types.ApplicationAnswered answered) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Send(GuildPacket.NotifyApplication(answered.RequestorName, answered.ApplicantName, answered.ApplicationId, answered.Accepted));
        }

        return new GuildResponse();
    }

    // Guild 48 (CGuildManager::OnPacketMyJoinRequestRemoved), to the applicant. The client reads it only while
    // it has no guild, so it goes out before the guild is loaded.
    private GuildResponse GuildApplicationResult(long guildId, IEnumerable<long> receiverIds, GuildRequest.Types.ApplicationResult result) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session) || session.Guild.Guild != null) {
                continue;
            }

            session.Send(GuildPacket.NotifyApplicant(result.GuildName, result.ApplicationId, result.Joined));
            if (!result.Joined) {
                continue;
            }

            try {
                Maple2.Server.World.Service.GuildInfoResponse response = session.World.GuildInfo(new Maple2.Server.World.Service.GuildInfoRequest { GuildId = guildId });
                if (response.Guild != null && session.Guild.SetGuild(response.Guild)) {
                    session.Guild.Load();
                    session.RunAsPlayer(session.CountGuildJoin);
                }
            } catch (RpcException) { /* the guild is loaded, and the join counted, at the next login */ }
        }

        return new GuildResponse();
    }

    private GuildResponse RenameGuild(IEnumerable<long> receiverIds, GuildRequest.Types.Rename rename) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Guild.Rename(rename.Name);
        }

        return new GuildResponse();
    }

    private GuildResponse UpdateGuildEmblem(IEnumerable<long> receiverIds, GuildRequest.Types.UpdateEmblem update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Guild.UpdateEmblem(update.RequestorName, update.Emblem);
        }

        return new GuildResponse();
    }

    private GuildResponse UpdateGuildPoster(IEnumerable<long> receiverIds, GuildRequest.Types.UpdatePoster update) {
        foreach (long characterId in receiverIds) {
            if (!TryGetTold(characterId, told => told.Guild, out GameSession? session)) {
                continue;
            }

            session.Guild.AddOrUpdatePoster(new GuildPoster {
                Id = update.Id,
                Picture = update.Picture,
                OwnerId = update.OwnerId,
                OwnerName = update.OwnerName,
                ResourceId = update.ResourceId,
            });
        }

        return new GuildResponse();
    }
}
