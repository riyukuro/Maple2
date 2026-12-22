using Grpc.Core;
using Maple2.Database.Model;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.World;
using Maple2.Server.World.Login;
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
    // The web login's tickets and failed tries (WorldServer's single ones); without them no ticket is given or taken.
    private readonly LoginTickets? tickets;
    private readonly LoginTryLimiter? tries;

    private readonly ILogger logger = Log.Logger.ForContext<GlobalService>();
    private static readonly object createLock = new();

    // One constructor only: gRPC builds the service with ActivatorUtilities.CreateFactory, which refuses a type with
    // two constructors it could call (every login failed with that). The gate comes from the container (WorldServer).
    public GlobalService(GameStorage gameStorage, ILoginGate? gate = null, LoginTickets? tickets = null, LoginTryLimiter? tries = null) {
        this.gameStorage = gameStorage;
        this.gate = gate;
        this.tickets = tickets;
        this.tries = tries;
    }

    // A ban's times are stored in UTC (CreateBan); the database gives them back with no kind.
    private static long UtcEpoch(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();

    public override Task<LoginResponse> Login(LoginRequest request, ServerCallContext context) {
        if (request.Ticket.Length > 0) {
            return Task.FromResult(TicketLogin(request));
        }
        // A test server (TestAccounts) also takes an empty id or password.
        if (!TestAccounts.Enabled && string.IsNullOrWhiteSpace(request.Username)) {
            return Task.FromResult(new LoginResponse {
                Code = LoginResponse.Types.Code.ErrorId,
                Message = "Invalid Id",
            });
        }

        if (!TestAccounts.Enabled && string.IsNullOrWhiteSpace(request.Password)) {
            return Task.FromResult(new LoginResponse {
                Code = LoginResponse.Types.Code.ErrorPassword,
                Message = "Invalid Password.",
            });
        }

        // Normalize username
        string username = request.Username.Trim().ToLower();
        string password = request.Password.Trim();
        var machineId = new Guid(request.MachineId);
        string clientIp = request.ClientIp;

        using GameStorage.Request db = gameStorage.Context();

        // Hardware and ip ban pre-check (no account context yet, prevents auto-registration for banned hardware)
        (bool IsBanned, Ban? Ban) hwStatus = db.GetBanStatus(null, clientIp, machineId);
        if (hwStatus is { IsBanned: true, Ban: not null }) {
            return Task.FromResult(new LoginResponse {
                Code = LoginResponse.Types.Code.Restricted,
                Message = hwStatus.Ban.Reason,
                AccountId = 0,
                BanStart = UtcEpoch(hwStatus.Ban.CreatedAt),
                BanExpiry = UtcEpoch(hwStatus.Ban.ExpiresAt),
            });
        }

        Account? account = db.GetAccount(username);
        if (account is null) {
            if (!Constant.AutoRegister) {
                return Task.FromResult(new LoginResponse {
                    Code = LoginResponse.Types.Code.ErrorId,
                    Message = "Account not found",
                });
            }

            // A new account is never a GM and never online: a refusal comes before it is made, so none is kept.
            if (Refused(0, false) is { } refusedNew) {
                return Task.FromResult(refusedNew);
            }
            Account? created = CreateAccount(username, password, machineId, out account);
            if (created != null) {
                return Task.FromResult(new LoginResponse { AccountId = created.Id });
            }
            // Another login made the account first: it is checked below as an existing one.
        }

        bool isPasswordValid = db.VerifyPassword(account.Id, password);
        if (!isPasswordValid) {
            return Task.FromResult(WrongPassword());
        }

        return Task.FromResult(Admit(db, account, machineId, clientIp));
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
        return account == null ? refused : Admit(db, account, machineId, request.ClientIp);
    }

    // The web login (an HTTPS endpoint of the web server): the password is checked as Login checks it (a new id makes
    // the account when AutoRegister is on), and a right one gets a one-use ticket for the login server. A wrong
    // password and an unknown id get the same answer; an id or address with too many failed tries is refused without
    // its password being checked.
    public override Task<TicketResponse> IssueTicket(TicketRequest request, ServerCallContext context) {
        return Task.FromResult(Ticket(request));
    }

    private TicketResponse Ticket(TicketRequest request) {
        if (tickets == null || tries == null) {
            return new TicketResponse { Result = new LoginResponse { Code = LoginResponse.Types.Code.ErrorPassport } };
        }
        string username = request.Username.Trim().ToLower();
        string password = request.Password.Trim();
        if (tries.Limited(username, request.ClientKey)) {
            return new TicketResponse { Result = WrongPassword(), Limited = true };
        }
        TicketResponse Failed() {
            tries.Failed(username, request.ClientKey);
            return new TicketResponse { Result = WrongPassword() };
        }
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password) || ResponseLoginData.IsTicket(username)) {
            return Failed();
        }

        Account? account;
        using (GameStorage.Request db = gameStorage.Context()) {
            account = db.GetAccount(username);
            if (account == null) {
                if (!Constant.AutoRegister) {
                    GameStorage.Request.VerifyNoAccount(password);
                    return Failed();
                }
                (bool IsBanned, Ban? Ban) hwStatus = db.GetBanStatus(null, request.ClientIp, default);
                if (hwStatus is { IsBanned: true, Ban: not null }) {
                    GameStorage.Request.VerifyNoAccount(password);
                    return Failed();
                }
                if (Refused(0, false) is { } refusedNew) {
                    return new TicketResponse { Result = refusedNew };
                }
            } else if (!db.VerifyPassword(account.Id, password)) {
                return Failed();
            }
        }
        // The machine id comes with the ticket login, which stores it as a password login does for a new account.
        if (account == null) {
            if (CreateAccount(username, password, default, out Account existing) == null) {
                // Another login made the account first: its password decides.
                using GameStorage.Request db = gameStorage.Context();
                if (!db.VerifyPassword(existing.Id, password)) {
                    return Failed();
                }
            }
            account = existing;
        }

        tries.Succeeded(username, request.ClientKey);
        return new TicketResponse {
            Result = new LoginResponse { AccountId = account.Id },
            Ticket = tickets.Issue(account.Id),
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
    private Account? CreateAccount(string username, string password, Guid machineId, out Account existing) {
        lock (createLock) {
            using (GameStorage.Request db = gameStorage.Context()) {
                Account? found = db.GetAccount(username);
                if (found != null) {
                    existing = found;
                    return null;
                }

                try {
                    db.BeginTransaction();
                    Account account = db.CreateAccount(new Account {
                        Username = username,
                        MachineId = machineId,
                    }, password);
                    db.Commit();
                    existing = account;
                    return account;
                } catch (DbUpdateException ex) {
                    logger.Warning(ex, "Account {Username} was not created, reading it back", username);
                }
            }

            using GameStorage.Request reread = gameStorage.Context();
            existing = reread.GetAccount(username)
                       ?? throw new RpcException(new Status(StatusCode.Internal, "Failed to create account."));
            return null;
        }
    }
}
