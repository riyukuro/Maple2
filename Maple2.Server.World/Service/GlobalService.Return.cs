using Grpc.Core;
using Maple2.Database.Storage;

// ReSharper disable once CheckNamespace
namespace Maple2.Server.Global.Service;

// The login after a planned restart (the ServerRestart extension, the MS2Godot client's docs/planned-restarts.md).
public partial class GlobalService {
    public override Task<ReturnProveResponse> ReturnProve(ReturnProveRequest request, ServerCallContext context) {
        ReturnProveResponse response = restarts?.Prove(request.PlanId.Span, request.ClientNonce.Span, request.ServerNonce.Span)
                                       ?? new ReturnProveResponse { Code = ReturnProveResponse.Types.Code.Unknown };
        // Up, but not open yet: the client asks again later, which costs no login of its note.
        if (response.Code == ReturnProveResponse.Types.Code.Ok && gate != null && (gate.Maintenance != null || gate.Load().Channels == 0)) {
            response = new ReturnProveResponse { Code = ReturnProveResponse.Types.Code.Wait };
        }
        return Task.FromResult(response);
    }

    private string? PasswordHash(long accountId) {
        using GameStorage.Request db = gameStorage.Context();
        return db.GetPasswordHash(accountId);
    }

    private LoginResponse ReturnLogin(LoginRequest request) {
        if (restarts == null || !restarts.TryUse(request.Return, PasswordHash, out long accountId, out string use)) {
            return new LoginResponse { Code = LoginResponse.Types.Code.ErrorPassport };
        }
        LoginResponse response = KnownLogin(request, accountId);
        if (response.Code != LoginResponse.Types.Code.Ok) {
            restarts.GiveBack(use);
        }
        return response;
    }
}
