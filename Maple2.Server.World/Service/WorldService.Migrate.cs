using System.Net;
using System.Security.Cryptography;
using Grpc.Core;
using Maple2.Model.Error;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Microsoft.Extensions.Caching.Memory;

namespace Maple2.Server.World.Service;

public partial class WorldService {
    private readonly record struct TokenEntry(Server Server, long AccountId, long CharacterId, Guid MachineId, int Channel, int MapId, int PortalId, int RoomId, long OwnerId, MigrationType Type, long PetUid = 0,
        float PositionX = 0, float PositionY = 0, float PositionZ = 0, bool PetAttackOff = false,
        bool KeptField = false, float KeptRotation = 0, bool Select = false);

    // Duration for which a token remains valid.
    private static readonly TimeSpan AuthExpiry = WorldServer.MigrationLifetime;

    private readonly IMemoryCache tokenCache;

    // The account's live tokens, kept in the token cache next to the tokens. A character select ends the earlier ones
    // (MigrateOutRequest.EndsEarlier): else a token left unused (another login of the account picked a character
    // before it arrived, the client was closed on the way, a channel change of a session a login kicked) still let
    // a second game session of the account in next to the first one. A move from a game session ends none: two moves
    // of one session can be under way at once (a field's warp next to the client's own move): the client stores the
    // address and token of each GameToGame it reads over the one before (CNetworkService::OnGameToGame), so it goes
    // with the last one it read before it reconnects. The entry (MigrateIn) then ends every token of the account,
    // the one it used and the others.
    private readonly record struct AccountTokenKey(long AccountId);

    // What became of a token, kept past its life for the log only: a refused entry says why its token is no good. A
    // note lets nobody in.
    private readonly record struct TokenNoteKey(ulong Token);
    private sealed record TokenNote(Server Server, long AccountId, int Channel, string? Ended = null);
    private static readonly TimeSpan NoteExpiry = AuthExpiry + TimeSpan.FromMinutes(10);

    private void End(ulong token, string how) {
        tokenCache.Remove(token);
        var key = new TokenNoteKey(token);
        // The first end counts: the token used is also among the account's tokens its entry ends.
        if (tokenCache.TryGetValue(key, out TokenNote? note) && note is { Ended: null }) {
            tokenCache.Set(key, note with { Ended = how }, NoteExpiry);
        }
    }

    // Where a token was given out for, and where it is asked at when that is another place (null: the login server or
    // a channel that does not say; 0 is the instanced channel). Not a reason of its own: a move that fails goes back
    // to the channel it left with the same token (CNetworkService::RestoreServerAddress).
    private static string Place(Server server, int channel, int? askedAt) {
        return server == Server.Login ? $"given out for the login server{(askedAt != null ? $", asked at channel {askedAt}" : "")}"
            : $"given out for channel {channel}{(askedAt != null && askedAt != channel ? $", asked at channel {askedAt}" : "")}";
    }

    private static int? AskedAt(MigrateInRequest request) => request.HasChannel ? request.Channel : null;

    // Why a token that is not live is refused, for the log of the server that asks. Never the token itself.
    private string WhyRefused(MigrateInRequest request) {
        if (!tokenCache.TryGetValue(new TokenNoteKey(request.Token), out TokenNote? note) || note == null) {
            return "unknown token (never given out by this World server, or long ago)";
        }
        string what = note.Ended ?? $"expired token (it lives {AuthExpiry.TotalSeconds:0} s)";
        string whose = note.AccountId == request.AccountId ? "" : " of another account";
        return $"{what}{whose}, {Place(note.Server, note.Channel, AskedAt(request))}";
    }
    private static readonly object TokenIssue = new();

    private void Issue(ulong token, TokenEntry entry, bool endsEarlier) {
        lock (TokenIssue) {
            var key = new AccountTokenKey(entry.AccountId);
            List<ulong> live = [];
            if (tokenCache.TryGetValue(key, out ulong[]? earlier) && earlier != null) {
                foreach (ulong old in earlier) {
                    if (endsEarlier) {
                        End(old, "ended token (the account picked a character again)");
                    } else if (tokenCache.TryGetValue(old, out _)) {
                        live.Add(old);
                    }
                }
            }
            live.Add(token);
            tokenCache.Set(token, entry, AuthExpiry);
            tokenCache.Set(new TokenNoteKey(token), new TokenNote(entry.Server, entry.AccountId, entry.Channel), NoteExpiry);
            tokenCache.Set(key, live.ToArray(), AuthExpiry);
        }
    }

    public override Task<MigrateOutResponse> MigrateOut(MigrateOutRequest request, ServerCallContext context) {
        ulong token = UniqueToken();

        switch (request.Server) {
            case Server.Login:
                var loginEntry = new TokenEntry(request.Server, request.AccountId, request.CharacterId, new Guid(request.MachineId), 0, 0, 0, 0, 0, MigrationType.Normal);
                Issue(token, loginEntry, request.EndsEarlier);
                return Task.FromResult(new MigrateOutResponse {
                    IpAddress = Target.LoginIp.ToString(),
                    Port = Target.LoginPort,
                    Token = token,
                });
            case Server.Game:
                if (channelClients.Count == 0) {
                    throw new RpcException(new Status(StatusCode.Unavailable, $"No available game channels"));
                }

                // Try to use requested channel or instanced channel
                if (request.InstancedContent && channelClients.TryGetInstancedChannelId(out int channel)) {
                    if (!channelClients.TryGetActiveEndpoint(channel, out _)) {
                        throw new RpcException(new Status(StatusCode.Unavailable, "No available instanced game channel"));
                    }
                } else {
                    channel = PickGameChannel(request.HasChannel ? request.Channel : null, request.ExactChannel,
                        id => channelClients.TryGetActiveEndpoint(id, out _), channelClients.HasListedChannel, channelClients.FirstChannel);
                    if (channel == -1) {
                        throw new RpcException(new Status(StatusCode.Unavailable, request.ExactChannel && request.HasChannel
                            ? $"Channel {request.Channel} is not available" : "No available game channels"));
                    }
                }

                if (!channelClients.TryGetActiveEndpoint(channel, out IPEndPoint? endpoint)) {
                    throw new RpcException(new Status(StatusCode.Unavailable, $"Channel {channel} not found"));
                }

                // A player who is online leaves the channel of the record: the heartbeat of that channel
                // must not mark them offline while the token is valid. A move inside the channel is not noted.
                if (playerLookup.TryGet(request.CharacterId, out Maple2.Model.Game.PlayerInfo? leaving) && leaving.Online) {
                    worldServer.Migrations.Begin(request.CharacterId, leaving.Channel, channel, DateTime.UtcNow);
                }

                var gameEntry = new TokenEntry(request.Server, request.AccountId, request.CharacterId, new Guid(request.MachineId), channel, request.MapId, request.PortalId, request.RoomId, request.OwnerId, request.Type, request.PetUid,
                    request.PositionX, request.PositionY, request.PositionZ, request.PetAttackOff, request.KeptField, request.KeptRotation, request.EndsEarlier);
                Issue(token, gameEntry, request.EndsEarlier);
                return Task.FromResult(new MigrateOutResponse {
                    IpAddress = endpoint.Address.ToString(),
                    Port = endpoint.Port,
                    Token = token,
                    Channel = channel,
                });
            default:
                throw new RpcException(new Status(StatusCode.InvalidArgument, $"Invalid server: {request.Server}"));
        }
    }

    // The channel of a move to a game server, -1 for none: the requested one when it is active; else the first
    // active one, unless the player picked (exact) a channel the World has that is not active: that one is refused.
    // A picked channel the World does not have goes to the first one: the client sends its saved last channel,
    // clamped to the channel count and not to a listed id (UIServerListDialog), so it can be a gap or a gone channel.
    public static int PickGameChannel(int? requested, bool exact, Func<int, bool> isActive, Func<int, bool> exists, Func<int> firstChannel) {
        if (requested is int wanted) {
            if (isActive(wanted)) {
                return wanted;
            }
            if (exact && exists(wanted)) {
                return -1;
            }
        }
        return firstChannel();
    }

    // A login of the account ends the tokens of the client it replaces: a token that client holds would else let it
    // into a game session the login's kick did not see (not loaded yet), next to the new login's own select.
    public override Task<EndTokensResponse> EndTokens(EndTokensRequest request, ServerCallContext context) {
        lock (TokenIssue) {
            // Also an entry whose token is used and that waits for an earlier session's end.
            worldServer?.Migrations.RefuseWaiting(request.AccountId);
            var key = new AccountTokenKey(request.AccountId);
            if (tokenCache.TryGetValue(key, out ulong[]? live) && live != null) {
                foreach (ulong token in live) {
                    End(token, "ended token (the account logged in again)");
                }
            }
            tokenCache.Remove(key);
        }
        return Task.FromResult(new EndTokensResponse());
    }

    public override Task<MigrateInResponse> MigrateIn(MigrateInRequest request, ServerCallContext context) {
        TokenEntry data;
        Task? earlier = null;
        object? wait = null;
        MigrationTracker.Arrival arrival = default;
        // Under the issue lock from the read to the remove: a token issued in between would else end this one only
        // after it was let in, and both would be used.
        lock (TokenIssue) {
            if (!tokenCache.TryGetValue(request.Token, out data)) {
                throw new RpcException(new Status(StatusCode.Unauthenticated, WhyRefused(request)));
            }

            if (data.AccountId != request.AccountId) {
                throw new RpcException(new Status(StatusCode.PermissionDenied, $"token of another account, {Place(data.Server, data.Channel, AskedAt(request))}"));
            }
            if (data.MachineId != new Guid(request.MachineId)) {
                throw new RpcException(new Status(StatusCode.FailedPrecondition, $"token of another machine, {Place(data.Server, data.Channel, AskedAt(request))}"));
            }

            // The entry ends every token of the account: two moves of one game session (a field warp next to the
            // client's own move) leave two tokens, and the one the client did not use would else let a second
            // session of the character in until it expires.
            End(request.Token, "used token");
            var key = new AccountTokenKey(data.AccountId);
            if (tokenCache.TryGetValue(key, out ulong[]? live) && live != null) {
                foreach (ulong token in live) {
                    End(token, "ended token (the account entered with another one)");
                }
            }
            tokenCache.Remove(key);
            // Noted before EndTokens can run: a login that finds the token used finds the note.
            // On the channel that asks: a move that failed comes back to the one it left (Place).
            if (data.Server == Server.Game || AskedAt(request) != null) {
                if (data is { Select: true, Server: Server.Game }) {
                    // One that still waits for an earlier session's end is not in the game, so it cannot be ended there.
                    worldServer.Migrations.RefuseWaiting(data.AccountId);
                    earlier = EndEarlierEntries(data.AccountId);
                    if (earlier != null) {
                        wait = worldServer.Migrations.BeginWait(data.AccountId);
                    }
                }
                arrival = worldServer.Migrations.Arrive(data.CharacterId, AskedAt(request) ?? data.Channel, DateTime.UtcNow, data.AccountId);
            }
        }
        if (earlier?.Wait(EarlierEntryWait) == false) {
            logger.Warning("Entry of account {AccountId}: the earlier session did not end in {Wait}", data.AccountId, EarlierEntryWait);
        }
        if (wait != null) {
            lock (TokenIssue) {
                if (!worldServer.Migrations.EndWait(data.AccountId, wait)) {
                    worldServer.Migrations.EndArrival(arrival);
                    throw new RpcException(new Status(StatusCode.FailedPrecondition,
                        $"the account logged in again or was disconnected while this entry waited, {Place(data.Server, data.Channel, AskedAt(request))}"));
                }
                // Its channel makes the session only now: the time it has for that starts here.
                worldServer.Migrations.Arrive(arrival.CharacterId, arrival.Channel, DateTime.UtcNow, arrival.AccountId);
            }
        }
        fieldWarLookup.Arrive(data.CharacterId, data.MapId, data.RoomId);
        return Task.FromResult(new MigrateInResponse {
            CharacterId = data.CharacterId,
            Channel = data.Channel,
            MapId = data.MapId,
            PortalId = data.PortalId,
            OwnerId = data.OwnerId,
            RoomId = data.RoomId,
            Type = data.Type,
            PetUid = data.PetUid,
            PetAttackOff = data.PetAttackOff,
            KeptField = data.KeptField,
            KeptRotation = data.KeptRotation,
            CharacterSelect = data.Select,
            // The spot the move names (the return field's saved spot, a warp to a player); 0 0 0 is the field's spawn.
            PositionX = data.PositionX,
            PositionY = data.PositionY,
            PositionZ = data.PositionZ,
        });
    }

    // Generates a 64-bit token that does not exist in cache.
    private ulong UniqueToken() {
        ulong token;
        do {
            token = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
        } while (tokenCache.TryGetValue(token, out _));

        return token;
    }

    public override Task<FieldResponse> Field(FieldRequest request, ServerCallContext context) {
        switch (request.FieldCase) {
            case FieldRequest.FieldOneofCase.CreateDungeon:
                return Task.FromResult(CreateDungeon(request));
            case FieldRequest.FieldOneofCase.DestroyDungeon:
            case FieldRequest.FieldOneofCase.CheckDungeon:
                return Task.FromResult(ForwardToRoomChannel(request));
            default:
                return Task.FromResult(new FieldResponse { Error = (int) MigrationError.ok });
        }
    }

    private FieldResponse CreateDungeon(FieldRequest request) {
        if (!channelClients.TryGetClient(channelClients.RoomChannel(), out Channel.Service.Channel.ChannelClient? client)) {
            return new FieldResponse {
                Error = (int) MigrationError.s_move_err_no_server,
            };
        }

        return client.Field(request);
    }

    // Dungeon rooms live on the room channel (the instanced-content channel, else the first channel), the one
    // CreateDungeon is sent to; a request to close a room or to ask whether it still runs goes there unchanged.
    private FieldResponse ForwardToRoomChannel(FieldRequest request) {
        if (!channelClients.TryGetClient(channelClients.RoomChannel(), out Channel.Service.Channel.ChannelClient? client)) {
            return new FieldResponse {
                Error = (int) MigrationError.s_move_err_no_server,
            };
        }

        return client.Field(request);
    }
}
