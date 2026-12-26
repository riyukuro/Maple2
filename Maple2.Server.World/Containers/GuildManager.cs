using System.Collections.Concurrent;
using System.Text.Json;
using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Server.Channel.Service;
using Maple2.Tools.Extensions;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using ChannelGuildResponse = Maple2.Server.Channel.Service.GuildResponse;
using Maple2.Model.Validators;

namespace Maple2.Server.World.Containers;

public class GuildManager : IDisposable {
    public required GameStorage GameStorage { get; init; }
    public required ChannelClientLookup ChannelClients { get; init; }
    public required TableMetadataStorage TableMetadata { get; init; }
    public required ItemMetadataStorage ItemMetadata { get; init; }
    public required ServerTableMetadataStorage ServerTableMetadata { get; init; }

    public readonly Guild Guild;
    private readonly ConcurrentDictionary<long, (string, DateTime)> pendingInvites;
    // The lock of the guild's own values. One join at a time, by invite or by request (the capacity check
    // and the insert are one step), and every change of the fund or the experience.
    // Lock order: a member's lock first, then this one (Donate takes both). No path takes a member's lock while it
    // holds this one, or two such paths deadlock; GuildLookup.NameLock goes after this one (Rename).
    // The members are told of a step's change after it released the lock, in the order of the steps (Broadcast): a slow
    // channel does not keep the guild's other requests waiting. So a change is broadcast inside its own step: after it,
    // another step could come in between and the members would keep the older of the two values.
    private readonly LockedSteps guildSteps = new();
    // Set by TryClose (a disband): no join after it.
    private bool closed;

    // Time of the last guild mail of each sender, for the server's limit. Old entries go on each insert.
    private readonly Dictionary<long, long> lastMail = new();

    public GuildManager(Guild guild) {
        Guild = guild;
        pendingInvites = new ConcurrentDictionary<long, (string, DateTime)>();
    }

    // The disband's check (no member but the leader) and the end of joins are one step under the guild lock.
    // Before, the check ran without it: a join between the check and the delete added a member to a guild that
    // was then deleted.
    public bool TryClose() {
        using (guildSteps.Enter()) {
            if (Guild.Members.Count > 1) {
                return false;
            }
            closed = true;
            return true;
        }
    }

    public void Dispose() {
        using (guildSteps.Enter()) {
            using GameStorage.Request db = GameStorage.Context();
            db.SaveGuild(Guild);
        }
    }

    // The weekly reset of the members held here; the database row is reset after it, so a later save of the
    // guild keeps the 0.
    // The contribution is reset outside the guild lock: each member under its own lock only (see guildSteps's
    // order), as a donation holds the member's lock while it waits for the guild lock.
    public void WeeklyReset() {
        GuildRules.ResetWeeklyContribution(Guild.Members.Values);
        using (guildSteps.Enter()) {
            GuildRules.ResetRaids(Guild.Members.Values);
        }
    }

    public bool HasPermission(long characterId, GuildPermission permission) {
        if (!Guild.Members.TryGetValue(characterId, out GuildMember? member)) {
            return false;
        }
        GuildRank? rank = Guild.Ranks.ElementAtOrDefault(member.Rank);
        return rank != null && rank.Permission.HasFlag(permission);
    }

    // The join request list is held by the members who may answer a request (the invite right), so the
    // request notices go to them only.
    public void BroadcastToApplicationHandlers(GuildRequest request, long exceptCharacterId = 0) {
        Broadcast(request, member => member.CharacterId != exceptCharacterId
                                     && HasPermission(member.CharacterId, GuildPermission.InviteMembers));
    }

    // done: run after the calls, with the channels' answers.
    public void Broadcast(GuildRequest request, Func<GuildMember, bool>? filter = null, Action<IList<ChannelGuildResponse>>? done = null) {
        if (request.GuildId > 0 && request.GuildId != Guild.Id) {
            throw new InvalidOperationException($"Broadcasting {request.GuildCase} for incorrect guild: {request.GuildId} => {Guild.Id}");
        }

        request.GuildId = Guild.Id;
        using (guildSteps.Enter()) {
            // The receivers are the members of this moment: a join tells the ones before it, an expel its target too.
            IEnumerable<GuildMember> receivers = filter == null ? Guild.Members.Values : Guild.Members.Values.Where(filter);
            (short Channel, long[] Ids)[] targets = receivers.GroupBy(member => member.Info.Channel)
                .Select(group => (group.Key, group.Select(member => member.Info.CharacterId).ToArray())).ToArray();
            LockedSteps.Defer(() => {
                var answers = new List<ChannelGuildResponse>();
                foreach ((short channel, long[] ids) in targets) {
                    if (!ChannelClients.TryGetClient(channel, out ChannelClient? client)) {
                        continue;
                    }

                    request.ReceiverIds.Clear();
                    request.ReceiverIds.AddRange(ids);

                    try {
                        answers.Add(client.Guild(request));
                    } catch { /* ignored */ }
                }
                done?.Invoke(answers);
            });
        }
    }

    public GuildError Invite(long requestorId, PlayerInfo player) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }
        GuildRank? rank = Guild.Ranks.ElementAtOrDefault(requestor.Rank);
        if (rank == null || !rank.Permission.HasFlag(GuildPermission.InviteMembers)) {
            return GuildError.s_guild_err_no_authority;
        }
        // The cap of the guild's level (guild.xml), not the stored default: 60 up to level 3, 100 at level 14.
        if (Guild.Members.Count >= GuildProperty().Capacity) {
            return GuildError.s_guild_err_full_member;
        }
        if (Guild.Members.ContainsKey(player.CharacterId)) {
            return GuildError.s_guild_err_already_exist;
        }
        // An offline player (channel -1) or one on no known channel: the client's "player not found" text (10), not 5.
        if (!ChannelClients.TryGetClient(player.Channel, out ChannelClient? client)) {
            return GuildError.s_guild_err_null_user;
        }

        try {
            pendingInvites[player.CharacterId] = (requestor.Name, DateTime.Now.AddSeconds(30));
            var request = new GuildRequest {
                GuildId = Guild.Id,
                ReceiverIds = { player.CharacterId },
                Invite = new GuildRequest.Types.Invite {
                    GuildName = Guild.Name,
                    SenderId = requestor.CharacterId,
                    SenderName = requestor.Name,
                },
            };

            GuildResponse response = client.Guild(request);
            return (GuildError) response.Error;
        } catch (RpcException) {
            return GuildError.s_guild_err_unknown;
        }
    }

    // beforeNotice goes to the members before the join notice: KMS2 sends the invite answer (Guild 6) first.
    // byApplication: requestorName accepted the member's own request instead of inviting them.
    public GuildError Join(string requestorName, PlayerInfo info, GuildRequest? beforeNotice = null, bool byApplication = false) {
        using (guildSteps.Enter()) {
            return JoinLocked(requestorName, info, beforeNotice, byApplication);
        }
    }

    private GuildError JoinLocked(string requestorName, PlayerInfo info, GuildRequest? beforeNotice, bool byApplication) {
        if (closed) {
            return GuildError.s_guild_err_null_guild;
        }
        if (Guild.Members.Count >= GuildProperty().Capacity) {
            return GuildError.s_guild_err_full_member;
        }
        if (Guild.Members.ContainsKey(info.CharacterId)) {
            return GuildError.s_guild_err_already_exist;
        }

        using GameStorage.Request db = GameStorage.Context();
        GuildMember? member = db.CreateGuildMember(Guild.Id, info);
        if (member == null) {
            return GuildError.s_guild_err_fail_addmember;
        }

        // Broadcast before adding this new member.
        if (beforeNotice != null) {
            Broadcast(beforeNotice);
        }
        Broadcast(new GuildRequest {
            AddMember = new GuildRequest.Types.AddMember {
                CharacterId = member.CharacterId,
                RequestorName = requestorName,
                Rank = member.Rank,
                JoinTime = member.JoinTime,
                ByApplication = byApplication,
            },
        });
        Guild.Members.TryAdd(member.CharacterId, member);
        return GuildError.none;
    }

    // Expel and Leave hold the guild lock, as a storage gift does from its receiver check to its mail: a member
    // removed meanwhile can not receive the gift.
    public GuildError Expel(long requestorId, long characterId) {
        using (guildSteps.Enter()) {
            return ExpelLocked(requestorId, characterId);
        }
    }

    private GuildError ExpelLocked(long requestorId, long characterId) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }
        GuildRank? rank = Guild.Ranks.ElementAtOrDefault(requestor.Rank);
        if (rank == null || !rank.Permission.HasFlag(GuildPermission.ExpelMembers)) {
            return GuildError.s_guild_err_no_authority;
        }
        if (characterId == Guild.LeaderCharacterId) {
            return GuildError.s_guild_err_expel_target_master;
        }
        if (!Guild.Members.TryGetValue(characterId, out GuildMember? member)) {
            return GuildError.s_guild_err_not_join_member;
        }
        // CGuildManager::SendGuildMode8 never sends the requestor's own name; it compares no ranks (GuildRules.IsExpelTarget).
        if (!GuildRules.IsExpelTarget(requestor.CharacterId, member.CharacterId)) {
            return GuildError.s_guild_err_no_authority;
        }

        using GameStorage.Request db = GameStorage.Context();
        if (!db.DeleteGuildMember(Guild.Id, member.CharacterId)) {
            return GuildError.s_guild_err_unknown;
        }

        // A member with a session gets Guild 9 from the broadcast; one without (offline, or between two channels, where
        // the record still names the channel it left) is told at its next entry (Guild 76).
        var notice = new GuildExpelNotice(requestor.Name, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Broadcast(new GuildRequest {
            RemoveMember = new GuildRequest.Types.RemoveMember {
                CharacterId = member.CharacterId,
                RequestorName = requestor.Name,
            },
        }, done: answers => {
            if (answers.Any(answer => answer.MemberTold)) {
                return;
            }
            using GameStorage.Request store = GameStorage.Context();
            if (!store.CreateGuildExpelNotice(member.CharacterId, notice)) {
                Serilog.Log.Warning("Failed to keep guild expel notice for {CharacterId}", member.CharacterId);
            }
        });
        Guild.Members.TryRemove(member.CharacterId, out _);
        return GuildError.none;
    }

    public GuildError Leave(long characterId) {
        using (guildSteps.Enter()) {
            return LeaveLocked(characterId);
        }
    }

    private GuildError LeaveLocked(long characterId) {
        if (characterId == Guild.LeaderCharacterId) {
            return GuildError.s_guild_err_cannot_leave_master;
        }
        if (!Guild.Members.TryGetValue(characterId, out GuildMember? member)) {
            return GuildError.s_guild_err_not_join_member;
        }

        using GameStorage.Request db = GameStorage.Context();
        if (!db.DeleteGuildMember(Guild.Id, member.CharacterId)) {
            return GuildError.s_guild_err_unknown;
        }

        Guild.Members.TryRemove(member.CharacterId, out _);
        Broadcast(new GuildRequest {
            RemoveMember = new GuildRequest.Types.RemoveMember {
                CharacterId = member.CharacterId,
            },
        });
        return GuildError.none;
    }

    // Under the guild lock, as an expel: a member expelled or a master changed meanwhile is not given a rank. The
    // member's row is stored at once; a failed write keeps the old rank and motto.
    public GuildError UpdateMember(long requestorId, long characterId, byte? rankId, string? message) {
        using (guildSteps.Enter()) {
            return UpdateMemberLocked(requestorId, characterId, rankId, message);
        }
    }

    private GuildError UpdateMemberLocked(long requestorId, long characterId, byte? rankId, string? message) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }
        if (!Guild.Members.TryGetValue(characterId, out GuildMember? member)) {
            return GuildError.s_guild_err_null_member;
        }

        if (rankId != null) {
            GuildRank? rank = Guild.Ranks.ElementAtOrDefault(requestor.Rank);
            if (rank == null || !rank.Permission.HasFlag(GuildPermission.EditRank)) {
                return GuildError.s_guild_err_no_authority;
            }
            // Rank 0 is the master's: it is not given here and the master does not leave it here (UpdateLeader does both).
            if (!GuildRules.IsAssignableRank((byte) rankId, Guild.Ranks.Count)) {
                return GuildError.s_guild_err_invalid_grade_index;
            }
            if (!GuildRules.CanChangeRankOf(member.Rank)) {
                return GuildError.s_guild_err_set_grade_failed;
            }
            // The client compares no ranks (GuildRules.CanChangeRankOf). Its rank box opens on the member's own rank,
            // so OK on it sends that rank: nothing to store, and not refused.
            if (member.Rank == rankId) {
                rankId = null;
            }
        }
        if (rankId != null) {
            byte oldRank = member.Rank;
            member.Rank = (byte) rankId;
            if (!TrySaveMember(member)) {
                member.Rank = oldRank;
                return GuildError.s_guild_err_unknown;
            }
            Broadcast(new GuildRequest {
                UpdateMember = new GuildRequest.Types.UpdateMember {
                    RequestorId = requestor.CharacterId,
                    CharacterId = member.CharacterId,
                    Rank = member.Rank,
                },
            });
        }
        if (message != null) {
            if (message.Length > Constant.MaxMottoLength) {
                return GuildError.s_guild_err_none;
            }

            string oldMessage = member.Message;
            member.Message = message;
            if (!TrySaveMember(member)) {
                member.Message = oldMessage;
                return GuildError.s_guild_err_unknown;
            }
            Broadcast(new GuildRequest {
                UpdateMember = new GuildRequest.Types.UpdateMember {
                    RequestorId = requestor.CharacterId,
                    CharacterId = member.CharacterId,
                    Message = member.Message,
                },
            });
        }

        return GuildError.none;
    }

    // The guild exp after a gain: a running GuildExp event adds its share, and the exp stops at int.MaxValue. When
    // several run, the one that started last gives the rate: the client keeps one rate, set by each GuildExp event as
    // it starts (GameEventGuildExp::OnStart -> CGameEventValueGuildExp::SetRate), and the guild dialog shows that one.
    // (The client also clears it when any of them ends; the server keeps the rate of the ones still running.)
    private int AddExp(int experience, int gain) {
        GameEvent? latest = ServerTableMetadata.GetGameEvents()
            .Where(gameEvent => gameEvent.Metadata.Type == GameEventType.GuildExp && gameEvent.IsActive(DateTime.Now))
            .OrderByDescending(gameEvent => gameEvent.Metadata.StartTime)
            .ThenByDescending(gameEvent => gameEvent.Id)
            .FirstOrDefault();
        int rate = latest?.Metadata.Data is EventRate eventRate ? eventRate.Rate : 0;
        long total = (long) experience + Math.Max(gain, 0) + EventSaleRules.EventBonus(gain, rate);
        return (int) Math.Min(total, int.MaxValue);
    }

    public GuildError CheckIn(long requestorId) {
        // The table's attend row (KR: 10).
        int contribution = ContributionOf(GuildContributionKind.Attend);

        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }

        // Tested and taken under the member's lock, as the donation: two check-ins that arrive together
        // (the channel tests its own copy of the member, which is behind until the update comes back) must
        // not both pay the guild and the member.
        lock (requestor) {
            long dayStart = GuildRules.DayStart();
            if (!GuildRules.CanCheckIn(requestor.JoinTime, requestor.CheckinTime, dayStart)) {
                return GuildError.s_guild_err_unknown;
            }
            requestor.CheckinTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            requestor.WeeklyContribution += contribution;
            requestor.TotalContribution += contribution;
        }

        // Under the guild lock, as every other change of the fund (donation, skill upgrade): an add made
        // outside it could be lost against one of those.
        int guildExp;
        int guildFund;
        using (guildSteps.Enter()) {
            GuildTable.Property property = GuildProperty();
            Guild.Experience = AddExp(Guild.Experience, property.CheckInExp);
            // The fund stops at the level's ceiling, as a donation is refused above it.
            Guild.Funds = GuildRules.AddFund(Guild.Funds, property.CheckInFund, property.FundMax);
            guildExp = Guild.Experience;
            guildFund = Guild.Funds;
            // Stored now: the guild search (and the guild list of a player outside it) reads the row, so a level
            // reached here showed the old level and member cap until the World server stopped. A failed save keeps
            // the gain here for the next save.
            TrySave();

            Broadcast(new GuildRequest {
                UpdateContribution = new GuildRequest.Types.UpdateContribution {
                    ContributorId = requestor.CharacterId,
                    GuildExp = guildExp,
                    GuildFund = guildFund,
                },
            });
            Broadcast(new GuildRequest {
                UpdateMember = new GuildRequest.Types.UpdateMember {
                    RequestorId = requestor.CharacterId,
                    CharacterId = requestor.CharacterId,
                    Contribution = contribution,
                    CheckInTime = requestor.CheckinTime,
                },
            });
        }

        return GuildError.none;
    }

    // Guild 92: the skill goes up one level and the fund pays the upgrade cost of the new level.
    public GuildError UpgradeBuff(long requestorId, int buffId) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }

        GuildBuff upgraded;
        int guildExp;
        int guildFund;
        using (guildSteps.Enter()) {
            int index = -1;
            for (int i = 0; i < Guild.Buffs.Count; i++) {
                if (Guild.Buffs[i].Id == buffId) {
                    index = i;
                    break;
                }
            }
            if (index < 0 || !TableMetadata.GuildTable.Buffs.TryGetValue(buffId, out IReadOnlyDictionary<short, GuildTable.Buff>? levels)) {
                return GuildError.s_guild_err_unknown;
            }

            GuildBuff buff = Guild.Buffs[index];
            levels.TryGetValue((short) buff.Level, out GuildTable.Buff? current);
            levels.TryGetValue((short) (buff.Level + 1), out GuildTable.Buff? next);
            GuildError error = GuildRules.CheckUpgradeSkill(requestorId == Guild.LeaderCharacterId, buffId, current, next,
                GuildProperty().Level, Guild.Funds);
            if (error != GuildError.none) {
                return error;
            }

            int oldFunds = Guild.Funds;
            Guild.Funds -= next!.UpgradeCost;
            upgraded = buff with { Level = buff.Level + 1 };
            Guild.Buffs[index] = upgraded;

            // Saved before the answer, as the donation and the NPC upgrade; a failed save undoes both values.
            bool saved = TrySave(row => row.Funds == Guild.Funds && row.Buffs.Contains(upgraded));
            if (!saved) {
                Guild.Funds = oldFunds;
                Guild.Buffs[index] = buff;
                return GuildError.s_guild_err_unknown;
            }
            guildExp = Guild.Experience;
            guildFund = Guild.Funds;

            // No contributor: the members get the new fund (51) without a contribution line.
            Broadcast(new GuildRequest {
                UpdateContribution = new GuildRequest.Types.UpdateContribution {
                    ContributorId = 0,
                    GuildExp = guildExp,
                    GuildFund = guildFund,
                },
            });
            Broadcast(new GuildRequest {
                UpgradeBuff = new GuildRequest.Types.UpgradeBuff {
                    RequestorName = requestor.Name,
                    Id = upgraded.Id,
                    Level = upgraded.Level,
                    ExpiryTime = upgraded.ExpiryTime,
                },
            });
        }

        return GuildError.none;
    }

    // Guild 90: the fund pays the cost of the skill at its level and the skill gets the time of use, which
    // the client counts the duration from. Saved before the answer; a failed save undoes both values.
    public GuildError UseBuff(long requestorId, int buffId) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }

        GuildBuff used;
        GuildTable.Buff? row;
        int guildExp;
        int guildFund;
        using (guildSteps.Enter()) {
            int index = -1;
            for (int i = 0; i < Guild.Buffs.Count; i++) {
                if (Guild.Buffs[i].Id == buffId) {
                    index = i;
                    break;
                }
            }
            if (index < 0 || !TableMetadata.GuildTable.Buffs.TryGetValue(buffId, out IReadOnlyDictionary<short, GuildTable.Buff>? levels)) {
                return GuildError.s_guild_err_unknown;
            }

            GuildBuff buff = Guild.Buffs[index];
            levels.TryGetValue((short) buff.Level, out row);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            int saleRate = EventSaleRules.RunningRate(ServerTableMetadata.GetGameEvents()
                .Where(gameEvent => gameEvent.Metadata.Type == GameEventType.GuildSkillSale && gameEvent.IsActive(DateTime.Now)));
            GuildError error = GuildRules.CheckUseSkill(requestorId == Guild.LeaderCharacterId, buffId, row,
                GuildProperty().Level, Guild.Funds, buff.ExpiryTime, now, saleRate);
            if (error != GuildError.none) {
                return error;
            }

            int oldFunds = Guild.Funds;
            Guild.Funds -= GuildRules.SaleCost(row!.Cost, saleRate);
            used = buff with { ExpiryTime = now };
            Guild.Buffs[index] = used;
            if (!TrySave(stored => stored.Funds == Guild.Funds && stored.Buffs.Contains(used))) {
                Guild.Funds = oldFunds;
                Guild.Buffs[index] = buff;
                return GuildError.s_guild_err_unknown;
            }
            guildExp = Guild.Experience;
            guildFund = Guild.Funds;

            // No contributor: the members get the new fund (51) without a contribution line, then the skill (54).
            Broadcast(new GuildRequest {
                UpdateContribution = new GuildRequest.Types.UpdateContribution {
                    ContributorId = 0,
                    GuildExp = guildExp,
                    GuildFund = guildFund,
                },
            });
            Broadcast(new GuildRequest {
                UseBuff = new GuildRequest.Types.UseBuff {
                    RequestorName = requestor.Name,
                    Id = used.Id,
                    Level = used.Level,
                    UseTime = used.ExpiryTime,
                    EffectId = row.Id,
                    EffectLevel = row.Level,
                    Duration = row.Duration * 60,
                },
            });
        }

        return GuildError.none;
    }

    // A guild quest's reward for the guild (completeReward guildExp and guildFund), from the member who completed it.
    // As a check-in's, it is added under the guild lock and saved with the guild; the fund stops at the level's
    // fundMax (GuildRules.AddFund), the ceiling the client's donation check keeps it under.
    public GuildError AddExpFund(long requestorId, int exp, int fund) => AddExpFund(requestorId, exp, fund, out _, out _);

    // The exp and the fund the guild got: the fund stops at the guild level's fund max.
    public GuildError AddExpFund(long requestorId, int exp, int fund, out int addedExp, out int addedFund) {
        addedExp = 0;
        addedFund = 0;
        if (!Guild.Members.ContainsKey(requestorId)) {
            return GuildError.s_guild_err_null_member;
        }
        if (exp <= 0 && fund <= 0) {
            return GuildError.none;
        }

        int guildExp;
        int guildFund;
        using (guildSteps.Enter()) {
            int oldExp = Guild.Experience;
            Guild.Experience = AddExp(oldExp, Math.Max(exp, 0));
            addedExp = Guild.Experience - oldExp;
            int oldFund = Guild.Funds;
            Guild.Funds = GuildRules.AddFund(Guild.Funds, fund, GuildProperty().FundMax);
            addedFund = Math.Max(Guild.Funds - oldFund, 0);
            guildExp = Guild.Experience;
            guildFund = Guild.Funds;
            // Stored now, as the check-in.
            TrySave();

            Broadcast(new GuildRequest {
                UpdateContribution = new GuildRequest.Types.UpdateContribution {
                    ContributorId = requestorId,
                    GuildExp = guildExp,
                    GuildFund = guildFund,
                },
            });
        }
        return GuildError.none;
    }

    // A guild shop buy paid from the guild fund (shop currency 7). The client offers it to the master only and the
    // fund must cover the price. A guild-fund product goes to the guild storage (`product`, amount above 0), stored
    // with the fund in the same save; a failed save undoes both. The fund is saved before the answer.
    public GuildError SpendFund(long requestorId, int amount, RewardItem product = default) {
        if (!Guild.Members.ContainsKey(requestorId)) {
            return GuildError.s_guild_err_null_member;
        }

        int guildExp;
        int guildFund;
        using (guildSteps.Enter()) {
            GuildError error = GuildRules.CheckSpendFund(requestorId == Guild.LeaderCharacterId, Guild.Funds, amount);
            if (error != GuildError.none) {
                return error;
            }

            int oldStored = product.Amount > 0 ? Guild.StoredAmount(product.ItemId, product.Rarity) : 0;
            if ((long) oldStored + product.Amount > int.MaxValue || product.Amount < 0) {
                return GuildError.s_guild_err_unknown;
            }
            int oldFunds = Guild.Funds;
            Guild.Funds -= amount;
            if (product.Amount > 0) {
                Guild.SetStored(product.ItemId, product.Rarity, oldStored + product.Amount);
            }
            if (!TrySave(row => row.Funds == Guild.Funds && (product.Amount <= 0
                    || row.StoredAmount(product.ItemId, product.Rarity) == oldStored + product.Amount))) {
                Guild.Funds = oldFunds;
                if (product.Amount > 0) {
                    Guild.SetStored(product.ItemId, product.Rarity, oldStored);
                }
                return GuildError.s_guild_err_unknown;
            }
            guildExp = Guild.Experience;
            guildFund = Guild.Funds;
            if (product.Amount > 0) {
                // Under the lock, so the members get the amounts in the order they were stored.
                BroadcastStorage(product.ItemId, product.Rarity, oldStored + product.Amount);
            }

            Broadcast(new GuildRequest {
                UpdateContribution = new GuildRequest.Types.UpdateContribution {
                    ContributorId = 0,
                    GuildExp = guildExp,
                    GuildFund = guildFund,
                },
            });
        }
        return GuildError.none;
    }

    // Guild 109: the master gives a stored item to a member by the system mail of the constant guildStorageItemMail.
    // The storage taken, the log row and the mail with its item are stored in one transaction before the answer; a
    // failed store gives nothing and puts the storage and the log back. The members get the amount left (110), the
    // receiver the mail notice.
    public GuildError StorageGift(long requestorId, int itemId, short rarity, int amount, string receiverName, byte[] rolls,
        out GuildMember? receiver) {
        receiver = null;
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }

        ConstantsTable constants = ServerTableMetadata.ConstantsTable;
        Mail? mail;
        using (guildSteps.Enter()) {
            receiver = Guild.Members.Values.FirstOrDefault(member => member.Name == receiverName);
            int stored = Guild.StoredAmount(itemId, rarity);
            ItemMetadata? metadata = ItemMetadata.TryGet(itemId, out ItemMetadata? found) && PlayedClientItems.CanCreate(found) ? found : null;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            GuildError error = GuildRules.CheckStorageGift(requestorId == Guild.LeaderCharacterId, receiver != null, amount,
                metadata?.Property.SlotMax ?? 0, stored, metadata?.Property.Tag == ItemTag.GuildStorageItemOnlyToMe,
                receiver?.CharacterId == requestorId, receiver?.JoinTime ?? 0, constants.guildStorageGiftNeedPeriod, now);
            if (error != GuildError.none) {
                return error;
            }
            if (metadata == null || receiver == null) {
                return GuildError.s_guild_err_unknown;
            }

            // The channel's rolls (ItemRolls); without them (or unreadable) the item is mailed bare. A stored rarity
            // of 0 or below is mailed at the rarity the channel rolled it at (ItemDropManager.CreateItem): the
            // option's constant id 1-6, else 1. The storage keeps its own key.
            int mailedRarity = rarity > 0 ? rarity
                : metadata.Option is { ConstantId: > 0 and < 7 } ? metadata.Option.ConstantId : 1;
            var gifted = new Item(metadata, mailedRarity, amount);
            ItemRolls.Apply(gifted, rolls);

            GuildStorageLog[] oldLog = Guild.StorageLogSnapshot();
            Guild.SetStored(itemId, rarity, stored - amount);
            var logged = new GuildStorageLog(requestor.AccountId, requestor.CharacterId, requestor.Name,
                receiver.AccountId, receiver.CharacterId, receiver.Name, itemId, rarity, amount, now);
            Guild.AddStorageLog(logged);
            bool sent;
            try {
                using GameStorage.Request db = GameStorage.Context();
                mail = db.GiftGuildStorageItem(Guild, new Mail {
                    ReceiverId = receiver.CharacterId,
                    Type = MailType.System,
                    Content = constants.guildStorageItemMail.ToString(),
                }, gifted);
                sent = mail != null;
            } catch (Exception) {
                // The commit may have gone through with its answer lost: the stored row tells. Putting the item
                // back while the mail was stored would give it twice (at the next save of the row).
                mail = null;
                sent = StoredRowHolds(row => row.StoredAmount(itemId, rarity) == stored - amount
                    && row.StorageLog.Contains(logged));
            }
            if (!sent) {
                Guild.SetStored(itemId, rarity, stored);
                lock (Guild.StorageLog) {
                    Guild.StorageLog.Clear();
                    foreach (GuildStorageLog entry in oldLog) {
                        Guild.StorageLog.Add(entry);
                    }
                }
                return GuildError.s_guild_err_unknown;
            }
            BroadcastStorage(itemId, rarity, stored - amount);
        }

        // Without the mail (a lost commit answer), the receiver finds it at the next look.
        if (mail != null && MailNotifyRules.Notify(receiver.Info) && ChannelClients.TryGetClient(receiver.Info.Channel, out ChannelClient? client)) {
            try {
                client.MailNotification(new MailNotificationRequest {
                    CharacterId = receiver.CharacterId,
                    MailId = mail.Id,
                });
            } catch (RpcException) { /* the mail is listed at the next look */ }
        }
        return GuildError.none;
    }

    private void BroadcastStorage(int itemId, short rarity, int amount) {
        Broadcast(new GuildRequest {
            UpdateStorage = new GuildRequest.Types.UpdateStorage {
                ItemId = itemId,
                Rarity = rarity,
                Amount = amount,
            },
        });
    }

    // A guild recall scroll: every member's channel offers the recall to its members but the requestor.
    public GuildError Recall(long requestorId, int mapId, long endTime) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }

        Broadcast(new GuildRequest {
            Recall = new GuildRequest.Types.Recall {
                CharacterId = requestorId,
                Name = requestor.Name,
                MapId = mapId,
                EndTime = endTime,
            },
        }, member => member.CharacterId != requestorId && member.Info.Online);
        return GuildError.none;
    }

    // Guild 99. The time of opening is kept in memory only: an event is open for 30 seconds
    // (GuildRules.EventOpenSeconds), so nothing is lost when World stops.
    public GuildError OpenEvent(long requestorId, int eventId) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }

        var opened = new GuildEvent(eventId, 0);
        using (guildSteps.Enter()) {
            int index = -1;
            for (int i = 0; i < Guild.Events.Count; i++) {
                if (Guild.Events[i].Id == eventId) {
                    index = i;
                    break;
                }
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            GuildError error = GuildRules.CheckOpenEvent(TableMetadata.GuildTable.Events?.ContainsKey(eventId) == true,
                Guild.CreationTime, HasPermission(requestorId, GuildPermission.StartMiniGame),
                index < 0 ? 0 : Guild.Events[index].Value, now);
            if (error != GuildError.none) {
                return error;
            }

            opened = new GuildEvent(eventId, (int) now);
            if (index < 0) {
                Guild.Events.Add(opened);
            } else {
                Guild.Events[index] = opened;
            }

            Broadcast(new GuildRequest {
                OpenEvent = new GuildRequest.Types.OpenEvent {
                    RequestorName = requestor.Name,
                    Id = opened.Id,
                    Time = opened.Value,
                },
            });
        }

        return GuildError.none;
    }

    public GuildEvent[] OpenedEvents() {
        using (guildSteps.Enter()) {
            return Guild.Events.ToArray();
        }
    }

    // Guild 71. The server's own flood guard (GuildRules.MailFloodGuardMilliseconds), kept here so that it holds on every
    // channel; the mail right is checked here too. The turn is taken before the channel writes the mails.
    public GuildError TakeMailTurn(long requestorId) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? _)) {
            return GuildError.s_guild_err_null_member;
        }
        if (!HasPermission(requestorId, GuildPermission.SendMail)) {
            return GuildError.s_guild_err_no_authority;
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (lastMail) {
            if (!GuildRules.TakeMailTurn(lastMail, requestorId, now)) {
                return GuildRules.MailCooldownError;
            }
        }
        return GuildError.none;
    }

    // Guild 101. The fund and the house are saved before the answer; a failed save undoes them.
    public GuildError UpgradeHouse(long requestorId, int theme) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }

        int guildExp;
        int guildFund;
        int rank;
        using (guildSteps.Enter()) {
            GuildTable.House? next = null;
            if (TableMetadata.GuildTable.Houses.TryGetValue(Guild.HouseRank + 1, out IReadOnlyDictionary<int, GuildTable.House>? themes)) {
                themes.TryGetValue(theme, out next);
            }
            GuildError error = GuildRules.CheckUpgradeHouse(requestorId == Guild.LeaderCharacterId, next,
                GuildProperty().Level, Guild.Funds);
            if (error != GuildError.none) {
                return error;
            }

            int oldFunds = Guild.Funds;
            int oldRank = Guild.HouseRank;
            int oldTheme = Guild.HouseTheme;
            Guild.Funds -= next!.UpgradeCost;
            Guild.HouseRank = oldRank + 1;
            Guild.HouseTheme = theme;
            if (!TrySave(row => row.Funds == Guild.Funds && row.HouseRank == Guild.HouseRank
                    && row.HouseTheme == theme)) {
                Guild.Funds = oldFunds;
                Guild.HouseRank = oldRank;
                Guild.HouseTheme = oldTheme;
                return GuildError.s_guild_err_unknown;
            }
            guildExp = Guild.Experience;
            guildFund = Guild.Funds;
            rank = Guild.HouseRank;

            BroadcastHouse(requestor.Name, guildExp, guildFund, rank, theme);
        }
        return GuildError.none;
    }

    // Guild 102. The fund and the theme are saved before the answer; a failed save undoes them.
    public GuildError ChangeHouseTheme(long requestorId, int theme) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }

        int guildExp;
        int guildFund;
        int rank;
        using (guildSteps.Enter()) {
            GuildTable.House? house = null;
            if (TableMetadata.GuildTable.Houses.TryGetValue(Guild.HouseRank, out IReadOnlyDictionary<int, GuildTable.House>? themes)) {
                themes.TryGetValue(theme, out house);
            }
            GuildError error = GuildRules.CheckChangeHouseTheme(requestorId == Guild.LeaderCharacterId, house,
                Guild.HouseTheme, theme, Guild.Funds);
            if (error != GuildError.none) {
                return error;
            }

            int oldFunds = Guild.Funds;
            int oldTheme = Guild.HouseTheme;
            Guild.Funds -= house!.ReThemeCost;
            Guild.HouseTheme = theme;
            if (!TrySave(row => row.Funds == Guild.Funds && row.HouseTheme == theme)) {
                Guild.Funds = oldFunds;
                Guild.HouseTheme = oldTheme;
                return GuildError.s_guild_err_unknown;
            }
            guildExp = Guild.Experience;
            guildFund = Guild.Funds;
            rank = Guild.HouseRank;

            BroadcastHouse(requestor.Name, guildExp, guildFund, rank, theme);
        }
        return GuildError.none;
    }

    // Saves the guild row; for a save whose failure the caller undoes, landed tells whether a stored row holds the
    // change. A false answer of the store wrote nothing. A thrown one can come after the commit went through (its
    // answer lost): then the row is read back, and the change counts as saved when the stored row holds it, so the
    // caller does not undo what the database keeps. Without landed, or when the row cannot be read, false.
    // A read-back proves a change only while the row held everything else of the memory: after a save that failed
    // and was kept (a check-in, a quest's exp and fund), a stored row can match the memory's new fund by chance. Then
    // the read-back is not trusted until a save goes through. certain: landed cannot match by chance.
    // alsoSave: what was paid for the change, in the same transaction (GameStorage.SaveGuild).
    private bool TrySave(Func<Guild, bool>? landed = null, Func<GameStorage.Request, bool>? alsoSave = null, bool certain = false) {
        try {
            using GameStorage.Request db = GameStorage.Context();
            bool saved = db.SaveGuild(Guild, alsoSave);
            if (saved) {
                rowBehind = false;
            } else if (landed == null) {
                rowBehind = true;
            }
            return saved;
        } catch (Exception) {
            if (landed == null) {
                rowBehind = true;
                return false;
            }
            return (certain || !rowBehind) && StoredRowHolds(landed);
        }
    }

    // Set by a failed save whose change the memory kept; under guildSteps as every save.
    private bool rowBehind;

    private bool StoredRowHolds(Func<Guild, bool> landed) {
        try {
            using GameStorage.Request db = GameStorage.Context();
            Guild? row = db.GetGuild(Guild.Id);
            return row != null && landed(row);
        } catch (Exception) {
            return false;
        }
    }

    private bool TrySaveMember(GuildMember member) {
        try {
            using GameStorage.Request db = GameStorage.Context();
            return db.SaveGuildMember(member);
        } catch (Exception) {
            return false;
        }
    }

    // No contributor: the members get the new fund (51) without a contribution line, then the house (57).
    private void BroadcastHouse(string requestorName, int guildExp, int guildFund, int rank, int theme) {
        Broadcast(new GuildRequest {
            UpdateContribution = new GuildRequest.Types.UpdateContribution {
                ContributorId = 0,
                GuildExp = guildExp,
                GuildFund = guildFund,
            },
        });
        Broadcast(new GuildRequest {
            UpdateHouse = new GuildRequest.Types.UpdateHouse {
                RequestorName = requestorName,
                Rank = rank,
                Theme = theme,
            },
        });
    }

    // Guild 114. The fund and the NPC are saved before the answer; a failed save undoes both.
    public GuildError UpgradeNpc(long requestorId, GuildNpcType type) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }

        GuildNpc upgraded;
        int guildExp;
        int guildFund;
        using (guildSteps.Enter()) {
            int index = -1;
            for (int i = 0; i < Guild.Npcs.Count; i++) {
                if (Guild.Npcs[i].Type == type) {
                    index = i;
                    break;
                }
            }
            int level = index < 0 ? 0 : Guild.Npcs[index].Level;

            GuildTable.Npc? next = null;
            if (level >= 0 && level < short.MaxValue
                && TableMetadata.GuildTable.Npcs.TryGetValue(type, out IReadOnlyDictionary<short, GuildTable.Npc>? levels)) {
                levels.TryGetValue((short) (level + 1), out next);
            }
            GuildError error = GuildRules.CheckUpgradeNpc(requestorId == Guild.LeaderCharacterId, next,
                GuildProperty().Level, Guild.HouseRank, Guild.Funds);
            if (error != GuildError.none) {
                return error;
            }

            int oldFunds = Guild.Funds;
            upgraded = new GuildNpc(type, level + 1);
            Guild.Funds -= next!.UpgradeCost;
            if (index < 0) {
                Guild.Npcs.Add(upgraded);
            } else {
                Guild.Npcs[index] = upgraded;
            }

            bool saved = TrySave(row => row.Funds == Guild.Funds && row.Npcs.Contains(upgraded));
            if (!saved) {
                Guild.Funds = oldFunds;
                if (index < 0) {
                    Guild.Npcs.Remove(upgraded);
                } else {
                    Guild.Npcs[index] = new GuildNpc(type, level);
                }
                return GuildError.s_guild_err_unknown;
            }
            guildExp = Guild.Experience;
            guildFund = Guild.Funds;

            // No contributor: the members get the new fund (51) without a contribution line.
            Broadcast(new GuildRequest {
                UpdateContribution = new GuildRequest.Types.UpdateContribution {
                    ContributorId = 0,
                    GuildExp = guildExp,
                    GuildFund = guildFund,
                },
            });
            Broadcast(new GuildRequest {
                UpgradeNpc = new GuildRequest.Types.UpgradeNpc {
                    RequestorName = requestor.Name,
                    Type = (int) upgraded.Type,
                    Level = upgraded.Level,
                },
            });
        }

        return GuildError.none;
    }

    // Guild 113. The channel has taken the member's meso before this call and gives it back on a refusal.
    // paid: the row of the taken meso (PendingItemKind.GuildDonation) is marked as counted in the save of the fund, which
    // tells the channel to reward the donor even when this answer is lost; without the row the meso was given back
    // already, and the donation is refused.
    public GuildError Donate(long requestorId, int count, long fund, out GuildMember? member, bool paid = false) {
        if (!Guild.Members.TryGetValue(requestorId, out member)) {
            return GuildError.s_guild_err_null_member;
        }

        GuildTable.Property property;
        using (guildSteps.Enter()) {
            property = GuildProperty(); // reads the experience, which changes under this lock
        }
        // The member's lock, then the guild's (guildSteps's order).
        lock (member) {
            long dayStart = GuildRules.DayStart();
            int today = GuildRules.DonationsToday(member.DailyDonationCount, member.DonationTime, dayStart);
            using (guildSteps.Enter()) {
                if (!Guild.Members.ContainsKey(requestorId)) { // left or expelled while the donation waited
                    return GuildError.s_guild_err_null_member;
                }
                if (!GuildRules.CanDonate(count, member.JoinTime, dayStart, today, property.DonateMax, Guild.Funds, fund,
                        Math.Min(property.FundMax, int.MaxValue))) {
                    return GuildError.s_guild_err_unknown;
                }

                // The donation is saved before it is answered: the channel has taken the meso by now, so
                // the fund may not be lost with the World process. A failed save puts the three values back.
                int oldFunds = Guild.Funds;
                int oldCount = member.DailyDonationCount;
                long oldTime = member.DonationTime;
                Guild.Funds += (int) fund;
                member.DailyDonationCount = today + count;
                member.DonationTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                bool saved = TrySave(row => row.Funds == Guild.Funds, paid ? db => db.CountPendingDonation(requestorId, fund, count) : null);
                if (!saved) {
                    Guild.Funds = oldFunds;
                    member.DailyDonationCount = oldCount;
                    member.DonationTime = oldTime;
                    return GuildError.s_guild_err_unknown;
                }
            }
        }

        // A step of its own, as the channels are not called under the member's lock: with the values of now, so a change
        // that came in between is not taken back on the members' side.
        using (guildSteps.Enter()) {
            Broadcast(new GuildRequest {
                UpdateContribution = new GuildRequest.Types.UpdateContribution {
                    ContributorId = member.CharacterId,
                    GuildExp = Guild.Experience,
                    GuildFund = Guild.Funds,
                },
            });
        }
        // Each donation is worth the table's donation row to the member (after the locks: AddContribution takes them).
        AddContribution(member.CharacterId, GuildContributionKind.Donation, count);

        return GuildError.none;
    }

    // Under the guild lock, as an expel and a leave: a new master expelled or gone meanwhile is not made master, and a
    // rank change cannot land between the two ranks. Stored at once (the guild row and both members); a failed write
    // keeps the old master.
    public GuildError UpdateLeader(long requestorId, long newLeaderId) {
        using (guildSteps.Enter()) {
            return UpdateLeaderLocked(requestorId, newLeaderId);
        }
    }

    private GuildError UpdateLeaderLocked(long requestorId, long newLeaderId) {
        if (requestorId != Guild.LeaderCharacterId) {
            return GuildError.s_guild_err_no_master;
        }
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? oldLeader)) {
            return GuildError.s_guild_err_null_member;
        }
        if (!Guild.Members.TryGetValue(newLeaderId, out GuildMember? newLeader)) {
            return GuildError.s_guild_err_null_member;
        }

        if (newLeader == oldLeader) {
            return GuildError.s_guild_err_unknown;
        }

        byte oldLeaderRank = oldLeader.Rank, newLeaderRank = newLeader.Rank;
        (long leaderCharacterId, long leaderAccountId, string leaderName) = (Guild.LeaderCharacterId, Guild.LeaderAccountId, Guild.LeaderName);
        oldLeader.Rank = 1; // Jr. Master
        newLeader.Rank = 0; // Master
        Guild.LeaderCharacterId = newLeader.CharacterId;
        Guild.LeaderAccountId = newLeader.AccountId;
        Guild.LeaderName = newLeader.Name;
        if (!TrySave(row => row.LeaderCharacterId == newLeader.CharacterId)) {
            oldLeader.Rank = oldLeaderRank;
            newLeader.Rank = newLeaderRank;
            (Guild.LeaderCharacterId, Guild.LeaderAccountId, Guild.LeaderName) = (leaderCharacterId, leaderAccountId, leaderName);
            return GuildError.s_guild_err_unknown;
        }

        Broadcast(new GuildRequest {
            UpdateLeader = new GuildRequest.Types.UpdateLeader {
                OldLeaderId = oldLeader.CharacterId,
                NewLeaderId = newLeader.CharacterId,
            },
        });

        return GuildError.none;
    }

    // Guild 35: every member, the requestor too, is told of a trophy grade the requestor earned.
    public GuildError TrophyNotice(long requestorId, int trophyId, int grade, bool lastGrade) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }

        Broadcast(new GuildRequest {
            TrophyNotice = new GuildRequest.Types.TrophyNotice {
                Name = requestor.Name,
                TrophyId = trophyId,
                Grade = grade,
                LastGrade = lastGrade,
            },
        });

        return GuildError.none;
    }

    // Guild 37: a member cleared a guild raid room (table/guildraid.xml); the member's value of the raid grows by
    // the raid's points (GuildRules.AddRaidClear) and every member is told the new value.
    public GuildError RaidClear(long requestorId, int dungeonRoomId) {
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }
        if (TableMetadata.GuildTable.Raids?.TryGetValue(dungeonRoomId, out GuildTable.Raid? raid) != true || raid == null) {
            return GuildError.s_guild_err_unknown;
        }

        // Under the guild's lock, as the other writers and the saves: two clears of one member, or a clear during a
        // save or the weekly reset, do not race on the raid map. Stored now, only the member's row: a failed save
        // keeps the value here for the next save of the guild.
        // The clear also adds the guild level's raid exp and fund (table/guildproperty.xml raidGuildExp,
        // raidGuildFund) times the raid's clearGuildExp and clearGuildFund: the guild window's exp and fund tooltips
        // name a guild raid clear as a source (s_guild_ui_info_guild_raid_tooltip, uiguilddialog.cpp:482, :497).
        // Chosen here: per member clear, as the raid's contribution row and points.
        int value;
        int guildExp;
        int guildFund;
        using (guildSteps.Enter()) {
            value = GuildRules.AddRaidClear(requestor, raid.DungeonRoomId, raid.ClearRaidPoint);
            TrySaveMember(requestor);
            GuildTable.Property property = GuildProperty();
            Guild.Experience = AddExp(Guild.Experience, GuildRules.RaidClearGain(property.RaidExp, raid.ClearGuildExp));
            Guild.Funds = GuildRules.AddFund(Guild.Funds, GuildRules.RaidClearGain(property.RaidFund, raid.ClearGuildFund), property.FundMax);
            guildExp = Guild.Experience;
            guildFund = Guild.Funds;
            // Stored now, as a check-in's gain; a failed save keeps the gain here for the next save.
            TrySave();

            Broadcast(new GuildRequest {
                UpdateContribution = new GuildRequest.Types.UpdateContribution {
                    ContributorId = requestor.CharacterId,
                    GuildExp = guildExp,
                    GuildFund = guildFund,
                },
            });
            Broadcast(new GuildRequest {
                MemberRaid = new GuildRequest.Types.MemberRaid {
                    Name = requestor.Name,
                    RaidId = raid.DungeonRoomId,
                    Value = value,
                },
            });
        }
        // A clear is worth the table's raid row to the member (after the guild's lock: AddContribution takes it).
        AddContribution(requestor.CharacterId, GuildContributionKind.Raid);

        return GuildError.none;
    }

    // A member's contribution of one kind (table/guildcontribution.xml), times times: nothing when the kind has no row.
    public GuildError AddContribution(long requestorId, string kind, int times = 1) {
        return AddContribution(requestorId, ContributionOf(kind) * times);
    }

    // Kept at 0 without the table (the client has no default; a made-up amount would hide stale data), but said
    // once: data ingested before table/guildcontribution.xml was read pays no contribution until a re-ingest.
    private static int warnedNoContributionTable;
    private int ContributionOf(string kind) {
        if (TableMetadata.GuildTable.Contributions is not { Count: > 0 } && Interlocked.Exchange(ref warnedNoContributionTable, 1) == 0) {
            Serilog.Log.Warning("Guild contribution table (table/guildcontribution.xml) is empty: no contribution is paid; re-ingest the data");
        }
        return TableMetadata.GuildTable.ContributionOf(kind);
    }

    // A member's contribution earned outside the guild dialog (the guild vs game's result): the member's weekly and
    // total contribution grow, and every member is told (Guild 53, as for a check-in, without its time).
    public GuildError AddContribution(long requestorId, int contribution) {
        if (contribution <= 0) {
            return GuildError.s_guild_err_unknown;
        }
        if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
            return GuildError.s_guild_err_null_member;
        }

        // Under the member's lock, as a check-in's add; stored now, only the member's row.
        lock (requestor) {
            requestor.WeeklyContribution += contribution;
            requestor.TotalContribution += contribution;
        }
        using (guildSteps.Enter()) {
            TrySaveMember(requestor);
        }

        Broadcast(new GuildRequest {
            UpdateMember = new GuildRequest.Types.UpdateMember {
                RequestorId = requestor.CharacterId,
                CharacterId = requestor.CharacterId,
                Contribution = contribution,
            },
        });

        return GuildError.none;
    }

    public GuildError UpdateNotice(long requestorId, string message) {
        // Stored at once under the guild lock, as a rank or the focus: before, the notice was kept only in memory
        // until another change saved the row, so a crash of the World server lost it. A failed save keeps the old one.
        using (guildSteps.Enter()) {
            if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
                return GuildError.s_guild_err_null_member;
            }
            GuildRank? rank = Guild.Ranks.ElementAtOrDefault(requestor.Rank);
            if (rank == null || !rank.Permission.HasFlag(GuildPermission.EditNotice)) {
                return GuildError.s_guild_err_no_authority;
            }
            if (message.Length > GuildRules.MaxNoticeLength) {
                return GuildError.s_guild_err_unknown;
            }

            string old = Guild.Notice;
            Guild.Notice = message;
            if (!TrySave(row => row.Notice == message)) {
                Guild.Notice = old;
                return GuildError.s_guild_err_unknown;
            }
            Broadcast(new GuildRequest {
                UpdateNotice = new GuildRequest.Types.UpdateNotice {
                    RequestorName = requestor.Name,
                    Message = message, // the notice this request stored, not one another officer set since
                },
            });
        }

        return GuildError.none;
    }

    // CGuildManager::SendGuildMode67: only the master edits a rank, and only one that exists (the guild
    // dialog edits the ranks it lists). The rank's name and permissions change; its members keep it.
    public GuildError UpdateRank(long requestorId, int rankId, string name, GuildPermission permission) {
        // Under the guild lock, as every save of the guild: a save may not run while a donation or an
        // upgrade is between its change and its own save. A failed save keeps the old rank, as the notice.
        using (guildSteps.Enter()) {
            if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
                return GuildError.s_guild_err_null_member;
            }
            if (Guild.LeaderCharacterId != requestorId) {
                return GuildError.s_guild_err_no_authority;
            }
            // Ranks are matched by their id, the index the client sends, not by list position.
            GuildRank? rank = Guild.Ranks.FirstOrDefault(r => r.Id == rankId);
            if (rank == null) {
                return GuildError.s_guild_err_invalid_grade_index;
            }
            if ((int) permission is < 0 or > 4095) {
                return GuildError.s_guild_err_invalid_grade_data;
            }

            string oldName = rank.Name;
            GuildPermission oldPermission = rank.Permission;
            rank.Name = name;
            rank.Permission = permission;
            if (!TrySave(row => row.Ranks.Any(stored => stored.Id == rankId && stored.Name == name && stored.Permission == permission))) {
                rank.Name = oldName;
                rank.Permission = oldPermission;
                return GuildError.s_guild_err_unknown;
            }

            Broadcast(new GuildRequest {
                UpdateRank = new GuildRequest.Types.UpdateRank {
                    RequestorName = requestor.Name,
                    RankId = rankId,
                    Name = name,
                    Permission = (int) permission,
                },
            });
        }

        return GuildError.none;
    }

    // CGuildManager::SendGuildMode68: sent by a member with the invite right (2). The search reads the
    // database, so the change is written at once.
    public GuildError UpdateFocus(long requestorId, bool listed, int focus) {
        // A failed save keeps the old focus, as the notice.
        using (guildSteps.Enter()) {
            if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
                return GuildError.s_guild_err_null_member;
            }
            GuildRank? rank = Guild.Ranks.ElementAtOrDefault(requestor.Rank);
            if (rank == null || !rank.Permission.HasFlag(GuildPermission.InviteMembers)) {
                return GuildError.s_guild_err_no_authority;
            }
            if ((focus & ~GuildRules.FocusMask) != 0) {
                return GuildError.s_guild_err_unknown;
            }

            bool oldListed = Guild.Listed;
            GuildFocus oldFocus = Guild.Focus;
            Guild.Listed = listed;
            Guild.Focus = (GuildFocus) focus;
            if (!TrySave(row => row.Listed == listed && row.Focus == (GuildFocus) focus)) {
                Guild.Listed = oldListed;
                Guild.Focus = oldFocus;
                return GuildError.s_guild_err_unknown;
            }

            Broadcast(new GuildRequest {
                UpdateFocus = new GuildRequest.Types.UpdateFocus {
                    RequestorName = requestor.Name,
                    Listed = listed,
                    Focus = focus,
                },
            });
        }

        return GuildError.none;
    }

    public GuildError UpdateEmblem(long requestorId, string emblem) {
        // A failed save keeps the old emblem, as the notice.
        using (guildSteps.Enter()) {
            if (!Guild.Members.TryGetValue(requestorId, out GuildMember? requestor)) {
                return GuildError.s_guild_err_null_member;
            }
            GuildRank? rank = Guild.Ranks.ElementAtOrDefault(requestor.Rank);
            if (rank == null || !rank.Permission.HasFlag(GuildPermission.EditEmblem)) {
                return GuildError.s_guild_err_no_authority;
            }

            string old = Guild.Emblem;
            Guild.Emblem = emblem;
            if (!TrySave(row => row.Emblem == emblem)) {
                Guild.Emblem = old;
                return GuildError.s_guild_err_unknown;
            }

            Broadcast(new GuildRequest {
                UpdateEmblem = new GuildRequest.Types.UpdateEmblem {
                    RequestorName = requestor.Name,
                    Emblem = emblem,
                },
            });
        }

        return GuildError.none;
    }

    // The guild rename ticket (item function ChangeGuildName): only the master may use it (the client checks this
    // too, ItemFunctionDispatch ChangeGuildName), and the name must not be taken by any guild.
    // paid: the row of the taken ticket (PendingItemKind.GuildRename) is used up in the save of the name; without it the
    // ticket was given back already, and the rename is refused.
    public GuildError Rename(long requestorId, string name, bool paid = false) {
        using (guildSteps.Enter()) {
            if (!Guild.Members.ContainsKey(requestorId)) {
                return GuildError.s_guild_err_null_member;
            }
            if (Guild.LeaderCharacterId != requestorId) {
                return GuildError.s_guild_err_no_master;
            }

            lock (GuildLookup.NameLock) {
                using (GameStorage.Request db = GameStorage.Context()) {
                    if (db.GuildExists(guildName: name)) {
                        return GuildError.s_guild_err_name_exist;
                    }
                }
                string old = Guild.Name;
                Guild.Name = name;
                // No guild had the name, so a stored row that has it now has it from this save.
                if (!TrySave(row => row.Name == name, paid ? db => db.TakePendingItemResult(requestorId, PendingItemKind.GuildRename) : null, certain: true)) {
                    Guild.Name = old;
                    return GuildError.s_guild_err_unknown;
                }
            }

            // Sent after both locks: a rename or a new guild does not wait for this one's channels.
            Broadcast(new GuildRequest {
                Rename = new GuildRequest.Types.Rename {
                    Name = name,
                },
            });
        }

        return GuildError.none;
    }

    public GuildError AddOrUpdatePoster(int id, string picture, long ownerId, string ownerName, long resourceId) {
        // Stored before the answer, under the guild lock as every save (the poster list is in the guild row): a poster
        // kept only in memory was lost on a World restart before the next guild save. A failed save undoes it.
        using (guildSteps.Enter()) {
            // Any member: the client asks for no rank right before a poster upload, unlike the emblem (64).
            if (!Guild.Members.ContainsKey(ownerId)) {
                return GuildError.s_guild_err_null_member;
            }

            int index = -1;
            for (int i = 0; i < Guild.Posters.Count; i++) {
                if (Guild.Posters[i].Id == id) {
                    index = i;
                    break;
                }
            }
            GuildPoster? oldPoster = index < 0 ? null : Guild.Posters[index];
            var poster = new GuildPoster {
                Id = id,
                Picture = picture,
                OwnerId = ownerId,
                OwnerName = ownerName,
                ResourceId = resourceId,
            };
            if (index < 0) {
                Guild.Posters.Add(poster);
            } else {
                Guild.Posters[index] = poster;
            }

            // The stored row keeps no resource id (only the upload staging reads it).
            if (!TrySave(row => row.Posters.Any(stored => stored.Id == id && stored.Picture == picture
                    && stored.OwnerId == ownerId && stored.OwnerName == ownerName))) {
                if (oldPoster == null) {
                    Guild.Posters.Remove(poster);
                } else {
                    Guild.Posters[index] = oldPoster;
                }
                return GuildError.s_guild_err_unknown;
            }

            Broadcast(new GuildRequest {
                UpdatePoster = new GuildRequest.Types.UpdatePoster {
                    Id = id,
                    Picture = picture,
                    OwnerId = ownerId,
                    OwnerName = ownerName,
                    ResourceId = resourceId,
                },
            });
        }
        return GuildError.none;
    }

    // The invited player logged out with the invite still open: the members get Guild 6 with reason 2, the client's
    // "logged out" text (CGuildManager mode 6, guildmanager.cpp:1636-1650, s_guild_join_reject_logout). Before, the
    // invite only expired here and the inviter was never told.
    public bool InviteeLoggedOut(long characterId, string name) {
        if (!pendingInvites.TryRemove(characterId, out (string, DateTime) invite) || invite.Item2 < DateTime.Now) {
            return false;
        }

        Broadcast(new GuildRequest {
            InviteReply = new GuildRequest.Types.InviteReply {
                Name = name,
                Reply = (int) GuildInvite.Response.RejectLogout,
            },
        });
        return true;
    }

    public string ConsumeInvite(long characterId) {
        foreach ((long id, (string name, DateTime expiryTime)) in pendingInvites) {
            // Remove any expired entries while iterating.
            if (expiryTime < DateTime.Now) {
                pendingInvites.Remove(id, out _);
                continue;
            }

            if (id == characterId) {
                pendingInvites.Remove(id, out _);
                return name;
            }
        }

        return string.Empty;
    }

    // The guild championship record moves into the current season (GuildPvp.Roll): a record of an earlier season
    // is closed with its rank among the guilds of that season, and the members' season counts start again.
    // Outside every season the record stays. True when it changed (then saved). The closed season's standings are
    // read before guildSteps is taken (a database query); a roll of another season in between takes rank 0.
    public bool RollPvp(DateTime now) {
        SeasonDataTable.Entry? season = GuildPvp.CurrentSeason(TableMetadata.SeasonDataTable.GuildPvp, now);
        if (season == null) {
            return false;
        }
        int closing;
        using (guildSteps.Enter()) {
            if (Guild.Pvp.SeasonId == season.Id) {
                return false;
            }
            closing = Guild.Pvp.SeasonId != 0 && (Guild.Pvp.Wins > 0 || Guild.Pvp.Losses > 0) ? Guild.Pvp.SeasonId : 0;
        }
        int closingRank = 0;
        if (closing != 0) {
            try {
                using GameStorage.Request db = GameStorage.Context();
                IList<GuildPvpStanding> standings = db.GetGuildPvpStandings(closing);
                int index = standings.ToList().FindIndex(standing => standing.GuildId == Guild.Id);
                closingRank = index < 0 ? 0 : index + 1;
            } catch (Exception) { /* the season row keeps rank 0 */ }
        }
        using (guildSteps.Enter()) {
            bool changed = Guild.Pvp.Roll(season.Id, closedId => {
                TableMetadata.SeasonDataTable.GuildPvp.TryGetValue(closedId, out SeasonDataTable.Entry? closed);
                return (closed, closedId == closing ? closingRank : 0);
            });
            if (!changed) {
                return false;
            }
            foreach (GuildMember member in Guild.Members.Values) {
                member.PvpSeasonCount = 0;
            }
            TrySave();
            return true;
        }
    }

    public GuildPvp PvpSnapshot() {
        using (guildSteps.Enter()) {
            return Guild.Pvp.Clone();
        }
    }

    // The World's registration state of the guild (GuildPvpLookup), sent with the guild to members who log in.
    public void SetPvpState(GuildPvpState state) {
        using (guildSteps.Enter()) {
            Guild.PvpState = state;
        }
    }

    // The members online, for the registration's minimum.
    public int OnlineCount() => Guild.Members.Values.Count(member => member.Info.Online);

    // A played championship match (one of the two guilds' view, Guild A = this guild): the win or loss counts, the
    // match goes into the history and the members who fought get a match more. Only a fought match (the winner won a
    // fought round) with one of this guild's members among the payable fighters (in the field at the end, under
    // their own daily cap) pays the reward, at most GuildPvp.DailyRewardCap times
    // a day, and only a match that pays moves the score by the points (GuildPvp.Settle). Saved; the members get the new record and the result (Guild 0x29, 0x2a).
    // Returns the new score, the change and whether the fighters get the reward.
    public (int Score, int Delta, bool Reward) EndPvp(GuildPvpMatch match, bool won, bool fought, int point, IReadOnlyCollection<long> fighters,
                                                      IReadOnlyCollection<long> payable, DateTime now) {
        var counts = new List<GuildRequest.Types.PvpRating.Types.Count>();
        string pvp;
        int score;
        int delta;
        bool reward;
        using (guildSteps.Enter()) {
            (delta, reward) = Guild.Pvp.Settle(fought, payable.Any(Guild.Members.ContainsKey), point, now);
            if (won) {
                Guild.Pvp.Wins++;
            } else {
                Guild.Pvp.Losses++;
            }
            Guild.Pvp.AddMatch(match);
            foreach (long characterId in fighters.Distinct()) {
                if (!Guild.Members.TryGetValue(characterId, out GuildMember? member)) {
                    continue;
                }
                member.PvpSeasonCount++;
                member.PvpTotalCount++;
                counts.Add(new GuildRequest.Types.PvpRating.Types.Count {
                    CharacterId = characterId,
                    Season = member.PvpSeasonCount,
                    Total = member.PvpTotalCount,
                });
            }
            TrySave();
            score = Guild.Pvp.Score;
            pvp = JsonSerializer.Serialize(Guild.Pvp);

            var rating = new GuildRequest.Types.PvpRating { Pvp = pvp, Won = won, Opponent = match.NameB };
            rating.Counts.AddRange(counts);
            Broadcast(new GuildRequest { PvpRating = rating }, member => member.Info.Online);
        }
        // A match that pays is worth the table's winPvp or losePvp row to each of this guild's payable fighters (the
        // fighters who get the reward), after the guild's lock: AddContribution takes it.
        if (reward) {
            string kind = won ? GuildContributionKind.WinPvp : GuildContributionKind.LosePvp;
            foreach (long characterId in payable.Distinct().Where(Guild.Members.ContainsKey)) {
                AddContribution(characterId, kind);
            }
        }
        return (score, delta, reward);
    }

    private GuildTable.Property GuildProperty() {
        return GuildRules.PropertyAt(TableMetadata.GuildTable.Properties, Guild.Experience)!;
    }
}
