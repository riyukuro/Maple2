using Grpc.Core;
using Maple2.Model.Game;

namespace Maple2.Server.World.Service;

public partial class WorldService {
    public override Task<PlayerWarpResponse> PlayerWarp(PlayerWarpRequest request, ServerCallContext context) {
        switch (request.RequestCase) {
            case PlayerWarpRequest.RequestOneofCase.GoToPlayer:
                return Task.FromResult(GoToPlayer(request, request.RequesterId));
            case PlayerWarpRequest.RequestOneofCase.RecallInvite:
                return Task.FromResult(Relay(request, request.RecallInvite.TargetId, RECALL_NOT_FOUND));
            case PlayerWarpRequest.RequestOneofCase.RecallResult:
                return Task.FromResult(Relay(request, request.RecallResult.CallerId, RECALL_NOT_FOUND));
            case PlayerWarpRequest.RequestOneofCase.HomeInvite:
                return Task.FromResult(Relay(request, request.HomeInvite.TargetId, HOME_INVITE_NOT_FOUND));
            case PlayerWarpRequest.RequestOneofCase.HomeInviteResult:
                return Task.FromResult(Relay(request, request.HomeInviteResult.InviterId, HOME_INVITE_NOT_FOUND));
            default:
                return Task.FromResult(new PlayerWarpResponse());
        }
    }

    // Passes a recall or home invite, or its result, to the server the receiver is on (a channel, or the server
    // that runs homes). notFound is the error when the receiver is not online there.
    private PlayerWarpResponse Relay(PlayerWarpRequest request, long receiverId, int notFound) {
        if (receiverId == 0 || !playerLookup.TryGet(receiverId, out PlayerInfo? info) || !info.Online
            || !channelClients.TryGetClient(info.Channel, out Channel.Service.Channel.ChannelClient? channelClient)) {
            return new PlayerWarpResponse {
                Error = notFound,
            };
        }

        try {
            return channelClient.PlayerWarp(request);
        } catch (RpcException) {
            return new PlayerWarpResponse {
                Error = notFound,
            };
        }
    }

    // The client's "not found" value of RecallUser kind 7.
    private const int RECALL_NOT_FOUND = 6;
    // Any nonzero error: the inviter is told the player is offline.
    private const int HOME_INVITE_NOT_FOUND = -1;

    private PlayerWarpResponse GoToPlayer(PlayerWarpRequest request, long requesterId) {
        if (request.GoToPlayer.CharacterId == 0) {
            return new PlayerWarpResponse {
                Error = -1,
            };
        }

        if (channelClients.TryGetClient(request.GoToPlayer.Channel, out Channel.Service.Channel.ChannelClient? channelClient)) {
            return channelClient.PlayerWarp(request);
        }

        return new PlayerWarpResponse {
            Error = -1,
        };
    }
}
