using Grpc.Core;
using Maple2.Database.Model;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.World;
using Maple2.Server.World.Login;
using Maple2.Server.World.Restart;
using Microsoft.EntityFrameworkCore;
using Serilog;
using ILogger = Serilog.ILogger;

// TODO: Move this to a Global server
// ReSharper disable once CheckNamespace
namespace Maple2.Server.Global.Service;

public partial class GlobalService : Global.GlobalBase {
    private readonly GameStorage gameStorage;
    // Maintenance and a full server (LoginGateRules); none in tests that check the account only.
    private readonly ILoginGate? gate;
    // The web login's tickets, and the tries of both logins (the container's single ones). Without them no ticket is
    // given or taken, and password logins have no limit.
    private readonly LoginTickets? tickets;
    private readonly LoginTryLimiter? tries;
    // The notes of a planned restart; without it none is taken.
    private readonly RestartPlans? restarts;

    private readonly ILogger logger = Log.Logger.ForContext<GlobalService>();
    private static readonly object createLock = new();
    // One for the process: gRPC builds a service per call.
    private static readonly PasswordWork passwords = new();
    private static readonly RefusalLogLimiter busyLines = new();

    // One constructor only: gRPC builds the service with ActivatorUtilities.CreateFactory, which refuses a type with
    // two constructors it could call (every login failed with that). The gate comes from the container (WorldServer).
    public GlobalService(GameStorage gameStorage, ILoginGate? gate = null, LoginTickets? tickets = null, LoginTryLimiter? tries = null, RestartPlans? restarts = null) {
        this.gameStorage = gameStorage;
        this.gate = gate;
        this.tickets = tickets;
        this.tries = tries;
        this.restarts = restarts;
    }

    // A ban's times are stored in UTC (CreateBan); the database gives them back with no kind.
    private static long UtcEpoch(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();

    public override async Task<LoginResponse> Login(LoginRequest request, ServerCallContext context) {
        if (request.Ticket.Length > 0) {
            return TicketLogin(request);
        }
        if (request.Return != null) {
            return ReturnLogin(request);
        }
        // A test server (TestAccounts) also takes an empty id or password.
        if (!TestAccounts.Enabled && string.IsNullOrWhiteSpace(request.Username)) {
            return new LoginResponse {
                Code = LoginResponse.Types.Code.ErrorId,
                Message = "Invalid Id",
            };
        }

        if (!TestAccounts.Enabled && string.IsNullOrWhiteSpace(request.Password)) {
            return new LoginResponse {
                Code = LoginResponse.Types.Code.ErrorPassword,
                Message = "Invalid Password.",
            };
        }

        // Normalize username
        string username = request.Username.Trim().ToLower();
        string password = request.Password.Trim();
        var machineId = new Guid(request.MachineId);
        string clientIp = request.ClientIp;

        // Hardware and ip ban pre-check (no account context yet, prevents auto-registration for banned hardware)
        using (GameStorage.Request db = gameStorage.Context()) {
            (bool IsBanned, Ban? Ban) hwStatus = db.GetBanStatus(null, clientIp, machineId);
            if (hwStatus is { IsBanned: true, Ban: not null }) {
                return new LoginResponse {
                    Code = LoginResponse.Types.Code.Restricted,
                    Message = hwStatus.Ban.Reason,
                    AccountId = 0,
                    BanStart = UtcEpoch(hwStatus.Ban.CreatedAt),
                    BanExpiry = UtcEpoch(hwStatus.Ban.ExpiresAt),
                };
            }
        }

        PasswordCheck check = await CheckPassword(username, password, AddressKey.Of(clientIp), clientIp, machineId, context);
        if (check.Account == null) {
            return check.Refusal ?? WrongPassword();
        }
        if (check.Created) {
            return new LoginResponse { AccountId = check.Account.Id };
        }

        using GameStorage.Request admit = gameStorage.Context();
        return LoggedIn(Admit(admit, check.Account, machineId, clientIp));
    }

    // What CheckPassword found: the account (Created: this login made it), or none with the refusal to answer (null: a
    // wrong password). Limited: refused by the try limit, with nothing checked.
    private readonly record struct PasswordCheck(Account? Account, LoginResponse? Refusal = null, bool Created = false, bool Limited = false);

    // The password check of both logins (the login dialog's and the web login's). A new id makes its account when
    // MS2_REGISTER says so (RegisterMode.Login). Everyone who may not log in gets the wrong password's answer, after
    // the time a password check takes: a wrong password, an unknown id that makes no account, a banned address with a
    // new id, and an address over its new accounts. A try over a limit gets that answer at once. The slow part runs in
    // PasswordWork, with no database connection, transaction or lock held; when that has no place or no time for it, the
    // answer is a full server, for any id, and the try is not counted. Whether there is a place is asked before the id is
    // looked up, so neither the answer nor its time tells whether the id is there.
    // address: what the limits count by (AddressKey).
    private async Task<PasswordCheck> CheckPassword(string username, string password, string address, string clientIp, Guid machineId, ServerCallContext? context) {
        long triedAt = 0, reservedAt = 0;
        if (tries != null && !tries.TryStart(username, address, out triedAt)) {
            return new PasswordCheck(null, Limited: true);
        }
        // The try stays counted once a hash was worked out for it, whatever comes after.
        bool worked = false;
        bool reserved = false;
        try {
            if (!passwords.HasPlace(Share(address))) {
                return Busy();
            }
            Account? account;
            string? hash = null;
            bool register = false;
            using (GameStorage.Request db = gameStorage.Context()) {
                account = db.GetAccount(username);
                if (account != null) {
                    hash = db.GetPasswordHash(account.Id);
                } else if (Target.Register == RegisterMode.Login) {
                    register = db.GetBanStatus(null, clientIp, machineId) is not { IsBanned: true, Ban: not null };
                }
            }

            if (register) {
                // A new account is never a GM and never online: a refusal comes before it is made, so none is kept.
                if (Refused(0, false) is { } refusedNew) {
                    return new PasswordCheck(null, refusedNew);
                }
                register = reserved = tries == null || tries.TryNewAccount(address, out reservedAt);
                if (!register) {
                    logger.Warning("No new account: {Address} made as many as NEW_ACCOUNTS_PER_ADDRESS allows", address);
                }
            }
            if (register) {
                (worked, string? made) = await Work(() => GameStorage.Request.HashPassword(password), address, context);
                if (made == null) {
                    return Busy();
                }
                Account? created = CreateAccount(username, made, machineId, out Account existing);
                if (created != null) {
                    reserved = false;
                    tries?.Succeeded(username, address, triedAt);
                    return new PasswordCheck(created, Created: true);
                }
                // Another login made the account first: its password decides.
                account = existing;
                using GameStorage.Request db = gameStorage.Context();
                hash = db.GetPasswordHash(existing.Id);
            }

            bool known = account != null;
            bool hashed = worked;
            worked = true;
            (bool done, bool matches) = await Work(() => {
                if (!known) {
                    GameStorage.Request.VerifyNoAccount(password);
                    return false;
                }
                return GameStorage.Request.PasswordMatches(password, hash);
            }, address, context);
            if (!done) {
                worked = hashed;
                return Busy();
            }
            if (!matches) {
                return new PasswordCheck(null);
            }
            tries?.Succeeded(username, address, triedAt);
            return new PasswordCheck(account);
        } finally {
            if (!worked) {
                tries?.Cancel(username, address, triedAt);
            }
            if (reserved) {
                tries?.CancelNewAccount(address, reservedAt);
            }
        }
    }

    // What an address's share of the places is counted by: only while the tries are counted by address too. With that off
    // (everyone comes from one address) there is no share.
    private string Share(string address) => tries is { CountsAddresses: true } ? address : "";

    // A hash or a check in PasswordWork; Done is false when it did not run.
    private async Task<(bool Done, T? Result)> Work<T>(Func<T> work, string address, ServerCallContext? context) {
        if (passwords.TryRun(work, Share(address), context?.CancellationToken ?? default) is not { } working) {
            return (false, default);
        }
        try {
            return (true, await working);
        } catch (OperationCanceledException) {
            return (false, default);
        }
    }

    // No place or no time for the password check.
    private PasswordCheck Busy() {
        LogBusy("A login");
        return new PasswordCheck(null, new LoginResponse { Code = LoginResponse.Types.Code.FullServer });
    }

    private void LogBusy(string what) {
        if (busyLines.ShouldLog(DateTime.UtcNow, out int leftOut)) {
            logger.Warning("{What:l} was refused: {Places} password checks are all there is time for ({LeftOut} refused since the last line)", what, passwords.Places, leftOut);
        }
    }

    private static LoginResponse WrongPassword() => new() {
        Code = LoginResponse.Types.Code.ErrorPassword,
        Message = "Incorrect Password.",
    };

    // A ticket from IssueTicket in place of the password: the ticket is used up here, then the login goes on as a
    // password login after its password check (machine id, bans, maintenance and a full server).
    private LoginResponse TicketLogin(LoginRequest request) {
        var refused = new LoginResponse {
            Code = LoginResponse.Types.Code.ErrorPassport,
        };
        if (tickets == null || !tickets.TryConsume(request.Ticket, out long accountId)) {
            return refused;
        }
        return LoggedIn(KnownLogin(request, accountId));
    }

    // A login whose account is proven already (a ticket, a note): the bans, then what every login goes through.
    private LoginResponse KnownLogin(LoginRequest request, long accountId) {
        var machineId = new Guid(request.MachineId);
        using GameStorage.Request db = gameStorage.Context();
        (bool IsBanned, Ban? Ban) hwStatus = db.GetBanStatus(null, request.ClientIp, machineId);
        if (hwStatus is { IsBanned: true, Ban: not null }) {
            return new LoginResponse {
                Code = LoginResponse.Types.Code.Restricted,
                Message = hwStatus.Ban.Reason,
                AccountId = 0,
                BanStart = UtcEpoch(hwStatus.Ban.CreatedAt),
                BanExpiry = UtcEpoch(hwStatus.Ban.ExpiresAt),
            };
        }
        Account? account = db.GetAccount(accountId);
        return account == null ? new LoginResponse { Code = LoginResponse.Types.Code.ErrorPassport } : Admit(db, account, machineId, request.ClientIp);
    }

    // The web login (an HTTPS endpoint of the web server): the password is checked as Login checks it, under the same
    // limits, and a right one gets a one-use ticket for the login server.
    public override async Task<TicketResponse> IssueTicket(TicketRequest request, ServerCallContext context) {
        if (tickets == null || tries == null) {
            return new TicketResponse { Result = new LoginResponse { Code = LoginResponse.Types.Code.ErrorPassport } };
        }
        string username = request.Username.Trim().ToLower();
        string password = request.Password.Trim();
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password) || ResponseLoginData.IsTicket(username)) {
            // Never an account: a failed try with nothing to check.
            return new TicketResponse { Result = WrongPassword(), Limited = !tries.TryStart(username, request.ClientKey, out _) };
        }

        // The machine id comes with the ticket login, which stores it as a password login does for a new account.
        PasswordCheck check = await CheckPassword(username, password, request.ClientKey, request.ClientIp, default, context);
        if (check.Account == null) {
            return new TicketResponse { Result = check.Refusal ?? WrongPassword(), Limited = check.Limited };
        }
        return new TicketResponse {
            Result = new LoginResponse { AccountId = check.Account.Id },
            Ticket = tickets.Issue(check.Account.Id),
        };
    }

    // The checks after the password (or the ticket): machine id, bans, maintenance and a full server.
    // An account made by the web login has no machine id until its first ticket login stores it: no mismatch then.
    private LoginResponse Admit(GameStorage.Request db, Account account, Guid machineId, string clientIp) {
        if (account.MachineId != default && account.MachineId != machineId) {
            logger.Warning("MachineId mismatch for account {AccountId}", account.Id);
            if (Constant.BlockLoginWithMismatchedMachineId) {
                return new LoginResponse {
                    Code = LoginResponse.Types.Code.BlockNexonSn,
                    Message = "MachineId mismatch",
                };
            }
        }

        if (account.MachineId == default) {
            db.UpdateMachineId(account.Id, machineId);
        }

        (bool IsBanned, Ban? Ban) status = db.GetBanStatus(account.Id, clientIp, machineId);
        if (status is { IsBanned: true, Ban: not null }) {
            return new LoginResponse {
                Code = LoginResponse.Types.Code.Restricted,
                Message = status.Ban.Reason,
                AccountId = account.Id,
                BanStart = UtcEpoch(status.Ban.CreatedAt),
                BanExpiry = UtcEpoch(status.Ban.ExpiresAt),
            };
        }

        if (Refused(account.Id, AdminLevel.IsGm(account.AdminPermissions)) is { } refused) {
            return refused;
        }

        return new LoginResponse { AccountId = account.Id };
    }

    // accountId 0: an account not made yet.
    private LoginResponse? Refused(long accountId, bool gm) {
        if (gate == null) {
            return null;
        }
        string? maintenance = gate.Maintenance;
        (int online, int channels) = gate.Load();
        LoginGateRules.Refusal refusal = LoginGateRules.Check(gm, maintenance != null,
            accountId != 0 && gate.AccountOnline(accountId), online, channels, Target.ChannelCapacity);
        return refusal switch {
            LoginGateRules.Refusal.Maintenance => new LoginResponse {
                Code = LoginResponse.Types.Code.Maintenance,
                Message = maintenance,
                AccountId = accountId,
            },
            LoginGateRules.Refusal.Full => new LoginResponse {
                Code = LoginResponse.Types.Code.FullServer,
                AccountId = accountId,
            },
            _ => null,
        };
    }

    // The client may open two login connections at once, and both find no account for a new name. The creates are
    // serialized and each looks again first; a create that still fails on the unique username (another writer) reads
    // the account back. Returns the new account, or null with the one another login made in existing.
    private Account? CreateAccount(string username, string passwordHash, Guid machineId, out Account existing) {
        lock (createLock) {
            using (GameStorage.Request db = gameStorage.Context()) {
                Account? found = db.GetAccount(username);
                if (found != null) {
                    existing = found;
                    return null;
                }

                try {
                    db.BeginTransaction();
                    Account account = db.CreateAccountWithHash(new Account {
                        Username = username,
                        MachineId = machineId,
                    }, passwordHash);
                    db.Commit();
                    existing = account;
                    return account;
                } catch (DbUpdateException ex) {
                    logger.Warning(ex, "An account was not created, reading it back");
                }
            }

            using GameStorage.Request reread = gameStorage.Context();
            existing = reread.GetAccount(username)
                       ?? throw new RpcException(new Status(StatusCode.Internal, "Failed to create account."));
            return null;
        }
    }
}
