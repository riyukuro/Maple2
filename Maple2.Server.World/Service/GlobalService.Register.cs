using Grpc.Core;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.World.Login;

// ReSharper disable once CheckNamespace
namespace Maple2.Server.Global.Service;

public partial class GlobalService {
    // Makes an account for a player who asked for one (the Register extension), as a first login does under
    // RegisterMode.Login: the same bans, maintenance and full server check, the same limits and counts, the slow hash in
    // PasswordWork with no connection or lock held, and the same CreateAccount. It never logs in.
    //
    // Whether the id is there is looked up last, so every refusal before it is the same for any id. Taken cannot be
    // hidden from a player who has to choose another id; it stays counted as a try, so the login's limits hold for whoever
    // asks for one id after another, and a free id is not told without making its account. So a request without a place for
    // its hash is refused before that, and one whose turn then comes too late stays counted as well.
    public override async Task<RegisterResponse> Register(RegisterRequest request, ServerCallContext context) {
        if (Target.Register == RegisterMode.Off) {
            return Answered(RegisterResponse.Types.Answer.Closed);
        }
        if (RegisterRules.Check(request.Id, request.Region, request.Password) is { } notAllowed) {
            return notAllowed;
        }
        string username = RegisterRules.AccountName(request.Id, request.Region);
        string address = AddressKey.Of(request.ClientIp);
        Guid.TryParse(request.MachineId, out Guid machineId);

        long triedAt = 0, reservedAt = 0;
        if (tries != null && !tries.TryStart(username, address, out triedAt)) {
            return Answered(RegisterResponse.Types.Answer.Limited);
        }
        bool counts = false;
        bool reserved = false;
        try {
            if (!passwords.HasPlace(Share(address))) {
                return NoPlace();
            }
            using (GameStorage.Request db = gameStorage.Context()) {
                if (db.GetBanStatus(null, request.ClientIp, machineId) is { IsBanned: true, Ban: not null }) {
                    return Answered(RegisterResponse.Types.Answer.Closed);
                }
            }
            if (Refused(0, false) != null) {
                return Answered(RegisterResponse.Types.Answer.Closed);
            }
            if (tries != null && !tries.TryNewAccount(address, out reservedAt)) {
                logger.Warning("No new account: {Address} made as many as NEW_ACCOUNTS_PER_ADDRESS allows", address);
                return Answered(RegisterResponse.Types.Answer.Limited);
            }
            reserved = true;

            bool taken;
            using (GameStorage.Request db = gameStorage.Context()) {
                taken = db.GetAccount(username) != null;
            }
            counts = true;
            if (taken) {
                return Answered(RegisterResponse.Types.Answer.Taken);
            }
            (_, string? hash) = await Work(() => GameStorage.Request.HashPassword(request.Password), address, context);
            if (hash == null) {
                return NoPlace();
            }
            if (CreateAccount(username, hash, machineId, out Account _) == null) {
                return Answered(RegisterResponse.Types.Answer.Taken);
            }
            reserved = false;
            tries?.Succeeded(username, address, triedAt);
            return Answered(RegisterResponse.Types.Answer.Made);
        } finally {
            if (!counts) {
                tries?.Cancel(username, address, triedAt);
            }
            if (reserved) {
                tries?.CancelNewAccount(address, reservedAt);
            }
        }
    }

    private RegisterResponse NoPlace() {
        LogBusy("A new account");
        return Answered(RegisterResponse.Types.Answer.Limited);
    }

    private static RegisterResponse Answered(RegisterResponse.Types.Answer answer) => new() { Answer = answer };
}
