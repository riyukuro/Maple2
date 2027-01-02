using System.Diagnostics;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Helpers;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;
using Enum = System.Enum;

namespace Maple2.Server.World.Service;

public partial class WorldService {
    public override Task<PlayerInfoResponse> PlayerInfo(PlayerInfoRequest request, ServerCallContext context) {
        if (request is { CharacterId: <= 0 }) {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"AccountId and CharacterId not specified"));
        }

        if (!playerLookup.TryGet(request.CharacterId, out PlayerInfo? info)) {
            throw new RpcException(new Status(StatusCode.NotFound, $"Invalid character: {request.CharacterId}"));
        }

        return Task.FromResult(PlayerInfoResponse(info));
    }

    public override Task<PlayerInfoResponse> AccountInfo(PlayerInfoRequest request, ServerCallContext context) {
        if (request is { AccountId: <= 0 }) {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"AccountId not specified"));
        }

        // Read before the record: a session that ends its load meanwhile is in the record by then.
        MigrationTracker.Arrival? entering = worldServer?.Migrations.ArrivalOfAccount(request.AccountId, DateTime.UtcNow);
        if (playerLookup.TryGetByAccountId(request.AccountId, out PlayerInfo? info)) {
            return Task.FromResult(PlayerInfoResponse(info));
        }

        // A session that still loads: its record is written after the load. It is in the game all the same, else a
        // login or a character select of the account goes on next to it and both play.
        if (entering is { } arrival && playerLookup.TryGet(arrival.CharacterId, out info)) {
            PlayerInfoResponse response = PlayerInfoResponse(info);
            response.Channel = arrival.Channel;
            return Task.FromResult(response);
        }
        return Task.FromResult(new PlayerInfoResponse());
    }

    public override Task<PlayerUpdateResponse> UpdatePlayer(PlayerUpdateRequest request, ServerCallContext context) {
        if (request is { HasGender: true, Gender: not (0 or 1) }) {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Player updated with invalid gender: {request.Gender}"));
        }
        if (request.HasJob && !Enum.IsDefined((Job) request.Job)) {
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"Player updated with invalid job: {request.Job}"));
        }

        // A channel's logout is checked against the record (ApplyLogout): a login on another channel since keeps it,
        // and the late logout (sent after the final save) changes nothing, its cleanups below included.
        bool logout = request is { HasChannel: true, Channel: < 0, HasFromChannel: true };
        if (logout && !playerLookup.ApplyLogout(request)) {
            return Task.FromResult(new PlayerUpdateResponse());
        }

        // A written channel ends the channel change of that player: the login on the new channel or a logout.
        if (request.HasChannel) {
            worldServer.Migrations.End(request.CharacterId);
            // A logout (channel -1, written only when the session ends without a move) leaves the rank duel queue.
            if (request.Channel < 0) {
                pvpLookup.Remove(request.CharacterId);
                // An invite still open to the player can no longer be answered: the inviting guild or club is told.
                if (playerLookup.TryGet(request.CharacterId, out PlayerInfo? leaving)) {
                    guildLookup.InviteeLoggedOut(request.CharacterId, leaving.Name);
                    clubLookup.InviteeLoggedOut(request.CharacterId, leaving.Name);
                }
            }
        }

        // TODO: How should we handle failed updated?
        if (!logout) {
            playerLookup.Update(request);
            // After the record: whoever asks in between finds the session in one of the two.
            if (request.HasChannel) {
                worldServer.Migrations.Arrived(request.CharacterId, request.Channel);
            }
        }
        return Task.FromResult(new PlayerUpdateResponse());
    }

    public override Task<MailNotificationResponse> MailNotification(MailNotificationRequest request, ServerCallContext context) {
        if (request is { CharacterId: <= 0, AccountId: <= 0 }) {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "AccountId and CharacterId not specified"));
        }

        if (!playerLookup.TryGet(request.CharacterId, out PlayerInfo? info)) {
            if (!playerLookup.TryGetByAccountId(request.AccountId, out info)) {
                return Task.FromResult(new MailNotificationResponse());
            }
        }
        if (!MailNotifyRules.Notify(info)) {
            return Task.FromResult(new MailNotificationResponse());
        }

        int channel = info.Channel;
        if (!channelClients.TryGetClient(channel, out ChannelClient? channelClient)) {
            logger.Error("No registry for channel: {Channel}", channel);
            return Task.FromResult(new MailNotificationResponse());
        }

        if (request.CharacterId <= 0) {
            request.CharacterId = info.CharacterId;
        }

        try {
            return Task.FromResult(channelClient.MailNotification(request));
        } catch (RpcException ex) when (NotReached(ex, channel, request.CharacterId)) {
            return Task.FromResult(new MailNotificationResponse());
        }
    }

    public override Task<DisconnectResponse> Disconnect(DisconnectRequest request, ServerCallContext context) {
        if (request is { CharacterId: <= 0, All: false }) {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "CharacterId not specified"));
        }

        ChannelClient? channelClient;

        if (request.All) {
            // Disconnect all players in the world.
            var unanswered = new HashSet<int>();
            foreach (PlayerInfo playerInfo in playerLookup.GetOnlinePlayerInfos()) {
                // don't dc players with admin or game master permissions
                if (AdminLevel.IsGm(playerInfo.AccountAdminPermissions)) {
                    continue;
                }
                // The record is set offline only while it still names the channel that was asked to disconnect.
                int askedChannel = playerInfo.Channel;
                if (unanswered.Contains(askedChannel)) {
                    continue;
                }
                if (!channelClients.TryGetClient(askedChannel, out channelClient)) {
                    logger.Error("No registry for channel: {Channel}", askedChannel);
                    continue;
                }

                // A channel that does not answer keeps its own players' records (they may still play there; the
                // heartbeat and the channel's health check settle them) and is not asked for each of them; the other
                // players are still disconnected.
                try {
                    channelClient.Disconnect(new DisconnectRequest {
                        CharacterId = playerInfo.CharacterId,
                    });
                } catch (RpcException ex) {
                    logger.Error(ex, "Disconnect all: {CharacterId} on channel {Channel} not disconnected", playerInfo.CharacterId, askedChannel);
                    if (ex.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded) {
                        unanswered.Add(askedChannel);
                    }
                    continue;
                }
                worldServer.SetOfflineIfOn(playerInfo, askedChannel);
            }
            return Task.FromResult(new DisconnectResponse {
                Success = true,
            });
        }

        // Before the record: a session that ends its load meanwhile is in the record by then.
        DateTime now = DateTime.UtcNow;
        MigrationTracker? arrivals = worldServer?.Migrations;
        MigrationTracker.Arrival? entering = arrivals?.ArrivalOfAccount(request.AccountId, now) ?? arrivals?.ArrivalOf(request.CharacterId, now);
        // A ban names the account: the player may be on another of its characters than the one named.
        PlayerInfo? info = null;
        if ((request.AccountId <= 0 || !playerLookup.TryGetByAccountId(request.AccountId, out info))
            && (!playerLookup.TryGet(request.CharacterId, out info) || info is { Online: false })) {
            if (entering is { } arrival && playerLookup.TryGet(arrival.CharacterId, out info)) {
                if (!request.Force && AdminLevel.IsGm(info.AccountAdminPermissions)) {
                    throw new RpcException(new Status(StatusCode.PermissionDenied, $"Cannot disconnect player with admin permissions: {info.CharacterId}"));
                }
                worldServer!.Migrations.RefuseWaiting(info.AccountId);
                return Task.FromResult(EndArrival(arrival, info));
            }
            logger.Error("Unable to find player info for character: {CharacterId}", request.CharacterId);
            throw new RpcException(new Status(StatusCode.NotFound, $"Unable to find: {request.CharacterId}"));
        }

        if (!request.Force && AdminLevel.IsGm(info.AccountAdminPermissions)) {
            throw new RpcException(new Status(StatusCode.PermissionDenied, $"Cannot disconnect player with admin permissions: {info.CharacterId}"));
        }
        worldServer.Migrations.RefuseWaiting(info.AccountId);
        return Task.FromResult(EndOnline(info));
    }

    // Ends the session of a player whose record names a channel.
    private DisconnectResponse EndOnline(PlayerInfo info) {
        int channel = info.Channel;
        // A player on the way to another channel: the session there can be loaded and play while the record still
        // names this channel (its login writes the new channel only after the load). Read before the record is set
        // offline, which ends the channel change.
        int target = worldServer.Migrations.TargetOf(info.CharacterId, channel, DateTime.UtcNow);
        // Read before the channels are asked: an arrival that ends after this is listed on its channel by then.
        bool arriving = worldServer.Migrations.IsArriving(info.CharacterId, DateTime.UtcNow);
        if (!channelClients.TryGetClient(channel, out ChannelClient? channelClient)) {
            logger.Error("No registry for channel: {Channel}", channel);
            return new DisconnectResponse();
        }

        // The session that arrived on the target is ended, else it plays on next to a login that ended "the account's
        // session" (a second client of the account would get in next to it). Asked also when the record's channel
        // finds one: that is the session that left, still closing after its move's save (its send queue's drain, its
        // field leave), while the client is already loading or playing on the target. Both are asked at once, and
        // each answers after its session's close (up to the channel's CloseWait); asked one after the other, the
        // login waited for both waits. The order does not matter: the session that left made its move's save before
        // it sent the move, and the target's load waited for that save (ClaimSession, the account lock).
        Task<DisconnectResponse>? targetKick = null;
        if (target != -1 && channelClients.TryGetClient(target, out ChannelClient? targetClient)) {
            targetKick = Task.Run(() => targetClient.Disconnect(new DisconnectRequest {
                CharacterId = info.CharacterId,
            }));
        }
        DisconnectResponse disconnectResponse = channelClient.Disconnect(new DisconnectRequest {
            CharacterId = info.CharacterId,
        });
        if (targetKick != null) {
            DisconnectResponse targetResponse = targetKick.GetAwaiter().GetResult();
            if (targetResponse.Success) {
                // Both had one: the session that left may still be closing.
                targetResponse.Ended &= !disconnectResponse.Success || disconnectResponse.Ended;
                disconnectResponse = targetResponse;
            }
        }

        // Neither has a session: the player lost the connection on the way (the token was not used), or the record is an
        // old one. The other channels are asked too: the note of a move ends after its lifetime, and a session that
        // took longer to load than that plays on a channel the World no longer has a name for.
        if (!disconnectResponse.Success) {
            disconnectResponse = DisconnectElsewhere(info.CharacterId, channel, targetKick != null ? target : -1);
        }
        // An entry that was let in and that its channel does not list yet: somebody is about to play.
        if (arriving) {
            disconnectResponse.Held = false;
            disconnectResponse.Ended = false;
        }

        logger.Information("Disconnect of character {CharacterId}: held {Held}", info.CharacterId, disconnectResponse.Held);
        worldServer.SetOfflineIfOn(info, channel);
        return disconnectResponse;
    }

    // How long a channel is asked for a session it was told to let in. It lists the session as soon as it has the
    // World's answer, before the load.
    internal static TimeSpan ArrivalListedWait { get; set; } = TimeSpan.FromSeconds(2); // tests shorten it
    private static readonly TimeSpan ArrivalAskGap = TimeSpan.FromMilliseconds(50);

    // Ends a session that was let in and still loads: the channel answers after the load and the session's last save.
    // Nobody was playing (Held) when the channel never lists it: the entry failed on the way.
    private DisconnectResponse EndArrival(MigrationTracker.Arrival arrival, PlayerInfo info) {
        var answer = new DisconnectResponse();
        if (channelClients.TryGetClient(arrival.Channel, out ChannelClient? client)) {
            long start = Stopwatch.GetTimestamp();
            while (true) {
                try {
                    answer = client.Disconnect(new DisconnectRequest { CharacterId = arrival.CharacterId });
                } catch (RpcException ex) {
                    logger.Error(ex, "Disconnect: {CharacterId}, entering on channel {Channel}, not disconnected", arrival.CharacterId, arrival.Channel);
                    // The session can still be there. An account is kept out for that only so long.
                    if (worldServer.Migrations.IsArriving(arrival.CharacterId, DateTime.UtcNow)) {
                        return new DisconnectResponse { Success = true };
                    }
                    break;
                }
                if (answer.Success || Stopwatch.GetElapsedTime(start) >= ArrivalListedWait) {
                    break;
                }
                Thread.Sleep(ArrivalAskGap);
            }
        }

        worldServer.Migrations.EndArrival(arrival);
        worldServer.SetOfflineIfOn(info, arrival.Channel);
        logger.Information("Disconnect of character {CharacterId}, entering on channel {Channel}: found {Found}", arrival.CharacterId,
            arrival.Channel, answer.Success);
        return answer.Success ? answer : new DisconnectResponse { Success = true, Held = true };
    }

    // How long the entry of a character select waits for the end of an earlier session: below the deadline of the
    // channel's MigrateIn call (30 s).
    internal static TimeSpan EarlierEntryWait { get; set; } = TimeSpan.FromSeconds(20); // tests shorten it

    // A character select ended the account's session before its token was made. What entered since then (another client
    // of the account, with a token used in between) is ended here, before this entry loads the account: the session in
    // the game, every one that still loads, and those whose end an entry before this one still waits for. Their saves
    // are then part of what this entry loads. An earlier session that takes longer stores nothing any more once this
    // one has claimed the account (ClaimSession). Called in the issue lock, which it does not wait in. Null: nobody.
    private Task? EndEarlierEntries(long accountId) {
        // The arrivals first: a session that ends its load meanwhile is in the record by then.
        List<Action> ends = [];
        foreach (MigrationTracker.Arrival arrival in worldServer.Migrations.ArrivalsOfAccount(accountId, DateTime.UtcNow)) {
            ends.Add(() => {
                if (playerLookup.TryGet(arrival.CharacterId, out PlayerInfo? info)) {
                    EndArrival(arrival, info);
                }
            });
        }
        if (playerLookup.TryGetByAccountId(accountId, out PlayerInfo? online)) {
            ends.Add(() => EndOnline(online));
        }
        if (ends.Count == 0 && !worldServer.Migrations.IsEnding(accountId)) {
            return null;
        }

        logger.Information("Entry of account {AccountId}: ending {Count} earlier sessions", accountId, ends.Count);
        return worldServer.Migrations.Ends(accountId, Task.WhenAll(ends.Select(end => Task.Run(() => {
            try {
                end();
            } catch (Exception ex) {
                // Also what is no RpcException: the client of a channel that was removed meanwhile.
                logger.Warning(ex, "Entry of account {AccountId}: an earlier session was not ended", accountId);
            }
        }))));
    }

    // Ends the character's session on every channel but the two that were asked. Nobody was playing (Held) when no
    // channel has a session: a login then goes on, as it does over a held one. Before, it was told once that the
    // account is in game. That answer stays where a session can still be there: a channel that did not answer.
    private DisconnectResponse DisconnectElsewhere(long characterId, int recordChannel, int target) {
        List<Task<(bool Answered, DisconnectResponse Response)>> asked = [];
        foreach ((int id, ChannelClient client) in channelClients) {
            if (id == recordChannel || id == target) {
                continue;
            }
            asked.Add(Task.Run(() => {
                try {
                    return (true, client.Disconnect(new DisconnectRequest { CharacterId = characterId }));
                } catch (Exception ex) {
                    logger.Warning(ex, "Disconnect: channel {Channel} did not answer for character {CharacterId}", id, characterId);
                    return (false, new DisconnectResponse());
                }
            }));
        }
        (bool Answered, DisconnectResponse Response)[] answers = Task.WhenAll(asked).GetAwaiter().GetResult();
        return new DisconnectResponse {
            Success = true,
            Held = answers.All(answer => answer.Answered && (!answer.Response.Success || answer.Response.Held)),
            Ended = answers.All(answer => answer.Answered && (!answer.Response.Success || answer.Response.Ended)),
        };
    }

    // An address ban: the address is known only to the channel the player is connected to. Every channel is asked, not
    // only the record's (during a channel change the record names the one the player left), and all at once: one that
    // does not answer delays the others' answers by nothing and is named in the response when nobody has the player.
    public override async Task<PlayerAddressResponse> PlayerAddress(PlayerAddressRequest request, ServerCallContext context) {
        if (request.AccountId <= 0) {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "AccountId not specified"));
        }

        var response = new PlayerAddressResponse();
        List<Task<(int Channel, string? Address)>> asked = [];
        foreach ((int id, ChannelClient client) in channelClients) {
            asked.Add(Task.Run(() => {
                try {
                    return (id, (string?) client.PlayerAddress(request).Address);
                } catch (RpcException ex) {
                    logger.Warning("PlayerAddress: channel {Channel} did not answer for account {AccountId}: {Status}", id, request.AccountId, ex.StatusCode);
                    return (id, null);
                } catch (Exception ex) {
                    // A client closed with its channel throws no RpcException; the others' answers still count.
                    logger.Warning(ex, "PlayerAddress: channel {Channel} could not be asked for account {AccountId}", id, request.AccountId);
                    return (id, null);
                }
            }));
        }
        while (asked.Count > 0) {
            Task<(int Channel, string? Address)> answered = await Task.WhenAny(asked);
            asked.Remove(answered);
            (int channel, string? address) = await answered;
            if (address == null) {
                response.Unanswered.Add(channel);
            } else if (address.Length > 0) {
                return new PlayerAddressResponse { Address = address };
            }
        }
        return response;
    }

    private static PlayerInfoResponse PlayerInfoResponse(PlayerInfo info) {
        lock (info) {
            return new PlayerInfoResponse {
                AccountId = info.AccountId,
                CharacterId = info.CharacterId,
                UpdateTime = info.UpdateTime,
                Name = info.Name,
                Motto = info.Motto,
                Picture = info.Picture,
                Gender = (int) info.Gender,
                Job = (int) info.Job,
                Level = info.Level,
                GearScore = info.GearScore,
                PremiumTime = info.PremiumTime,
                LastOnlineTime = info.LastOnlineTime,
                MapId = info.MapId,
                RoomId = info.RoomId,
                DungeonId = info.DungeonId,
                Channel = info.Channel,
                Health = new HealthUpdate {
                    CurrentHp = info.CurrentHp,
                    TotalHp = info.TotalHp,
                },
                DeathState = (int) info.DeathState,
                MentorRole = (int) info.MentorRole,
                AdminPermissions = (int) info.AccountAdminPermissions,
                GuildName = info.GuildName,
                GuildId = info.GuildId,
                Home = new HomeUpdate {
                    Name = info.HomeName,
                    MapId = info.PlotMapId,
                    PlotNumber = info.PlotNumber,
                    ApartmentNumber = info.ApartmentNumber,
                    ExpiryTime = new Timestamp {
                        Seconds = info.PlotExpiryTime,
                    },
                },
                Trophy = new TrophyUpdate {
                    Combat = info.AchievementInfo.Combat,
                    Adventure = info.AchievementInfo.Adventure,
                    Lifestyle = info.AchievementInfo.Lifestyle,
                },
                Clubs = {
                    info.ClubIds.Select(id => new ClubUpdate {
                        Id = id,
                    }),
                },
                DungeonEnterLimits = {
                    info.DungeonEnterLimits.Select(dungeon => new DungeonEnterLimitUpdate {
                        DungeonId = dungeon.Key,
                        Limit = (int) dungeon.Value,
                    }),
                },
            };
        }
    }
}
