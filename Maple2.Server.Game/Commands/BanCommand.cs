using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using System.Net;
using Serilog;

namespace Maple2.Server.Game.Commands;

public class BanCommand : GameCommand {
    private static ILogger Logger => Log.Logger.ForContext<BanCommand>();

    private readonly GameSession session;

    public BanCommand(GameSession session) : base(AdminPermissions.Ban, "ban", "Ban a player by character name.") {
        this.session = session;

        var characterArg = new Argument<string>("character", description: "Target character name.");
        var typeOpt = new Option<string>([
            "--type",
            "-t",
        ], () => "account", "Ban type: account | ip | hw (default: account).");
        var durationOpt = new Option<string>([
            "--duration",
            "-d",
        ], () => string.Empty, "Duration in days (e.g. 1d, 7d, 30d). Omit for permanent");
        var reasonArg = new Argument<string[]>("reason", () => [], "Optional reason words.");

        AddArgument(characterArg);
        AddOption(typeOpt);
        AddOption(durationOpt);
        AddArgument(reasonArg);
        this.SetHandler<InvocationContext, string, string, string, string[]>(Handle, characterArg, typeOpt, durationOpt, reasonArg);
    }

    private void Handle(InvocationContext ctx, string characterName, string type, string durationToken, string[] reasonWords) {
        string banType = type.ToLowerInvariant();
        if (banType != "account" && banType != "ip" && banType != "hw") {
            ctx.Console.Out.WriteLine("Invalid --type. Allowed: account | ip | hw");
            return;
        }

        TimeSpan? duration = null;
        if (!string.IsNullOrWhiteSpace(durationToken)) {
            if (!DurationParser.TryParse(durationToken, out TimeSpan span, "d")) {
                ctx.Console.Out.WriteLine($"Invalid duration '{durationToken}'. Only day durations supported (e.g. 1d, 7d, 30d)");
                return;
            }
            duration = span;
        }

        string reason = reasonWords.Length == 0 ? "No ban reason given" : string.Join(' ', reasonWords);
        DateTime? expiryUtc = duration == null ? null : DateTime.UtcNow.Add(duration.Value);

        if (string.IsNullOrWhiteSpace(characterName)) {
            ctx.Console.Out.WriteLine("Character name cannot be empty.");
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        long characterId = db.GetCharacterId(characterName);
        Account? targetAccount = db.GetAccountByCharacterName(characterName);
        if (targetAccount is null || characterId == 0) {
            ctx.Console.Out.WriteLine($"Character '{characterName}' not found.");
            ctx.ExitCode = 1;
            return;
        }

        if ((targetAccount.AdminPermissions & (AdminPermissions.GameMaster | AdminPermissions.Admin)) != 0) {
            ctx.Console.Out.WriteLine($"Cannot {banType} ban GM/Admin account '{characterName}'.");
            return;
        }

        switch (banType) {
            case "account":
                HandleAccountBan(ctx, db, targetAccount, characterId, reason, duration, expiryUtc);
                break;
            case "ip":
                HandleIpBan(ctx, db, targetAccount, characterId, reason);
                break;
            case "hw":
                HandleHardwareBan(ctx, db, targetAccount, characterId, reason);
                break;
        }
    }

    private void HandleAccountBan(InvocationContext ctx, GameStorage.Request db, Account targetAccount, long characterId, string reason, TimeSpan? duration, DateTime? expiryUtc) {
        if (db.GetBanStatus(targetAccount.Id, null, null).IsBanned) {
            ctx.Console.Out.WriteLine($"Account for '{targetAccount.Username}' already banned.");
            return;
        }

        string details = $"banned_by_id={session.AccountId};banned_by_name={session.PlayerName};issued_at={DateTime.UtcNow:O};expires_at={(expiryUtc?.ToString("O") ?? "permanent")}";
        long banIdNew = db.CreateBan(targetAccount.Id, reason, duration, details);
        LogBan("account", targetAccount.Id, banIdNew);
        string durationLabel = expiryUtc == null ? "Permanently" : $"until {expiryUtc:yyyy-MM-dd HH:mm:ss} UTC";
        ctx.Console.Out.WriteLine($"Banned '{targetAccount.Username}' (Account {targetAccount.Id}) {durationLabel}. BanId={banIdNew} Reason='{reason}'.");

        Kick(targetAccount.Id, characterId, targetAccount.Username);
    }

    private void HandleIpBan(InvocationContext ctx, GameStorage.Request db, Account targetAccount, long characterId, string reason) {
        // The player may be on another character of the account than the one named.
        if (!session.FindSession(characterId, out GameSession? targetSession)) {
            targetSession = session.FindSessionByAccountId(targetAccount.Id);
        }
        if (targetSession != null) {
            BanAddress(ctx.Console, db, targetAccount, characterId, reason, targetSession.ExtractIp());
            return;
        }

        // Not on this channel: every channel is asked through the World, off the field's thread, and the ban is made
        // and the GM told once they answered.
        ctx.Console.Out.WriteLine($"Player '{targetAccount.Username}' is not on this channel, asking the others.");
        session.FindAddress(targetAccount.Id).ContinueWith(find => {
            var console = new GameConsole(session);
            try {
                PlayerAddressResponse? found = find.Result;
                if (found == null) {
                    console.Out.WriteLine($"'{targetAccount.Username}' not banned: the World server did not answer.");
                } else if (found.Address.Length == 0) {
                    console.Out.WriteLine(found.Unanswered.Count == 0
                        ? $"Player '{targetAccount.Username}' must be online for IP ban (no stored IP)."
                        : $"'{targetAccount.Username}' not banned: not found, but channel {string.Join(", ", found.Unanswered.Order())} did not answer.");
                } else {
                    using GameStorage.Request banDb = session.GameStorage.Context();
                    BanAddress(console, banDb, targetAccount, characterId, reason, found.Address);
                }
            } catch (Exception ex) {
                Logger.Error(ex, "Address ban of account {AccountId} failed", targetAccount.Id);
                console.Out.WriteLine($"IP ban of '{targetAccount.Username}' failed.");
            }
        }, TaskScheduler.Default);
    }

    private void BanAddress(IConsole console, GameStorage.Request db, Account targetAccount, long characterId, string reason, string ip) {
        if (!IPAddress.TryParse(ip, out _)) {
            console.Out.WriteLine($"Failed to parse IP from '{ip}'.");
            return;
        }
        if (db.GetBanStatus(null, ip, null).IsBanned) {
            console.Out.WriteLine($"IP {ip} already banned.");
            return;
        }
        string details = $"banned_by_id={session.AccountId};banned_by_name={session.PlayerName};ip={ip};issued_at={DateTime.UtcNow:O};expires_at=permanent";
        long banId = db.CreateBan(targetAccount.Id, reason, null, details, ipAddress: ip);
        LogBan("address", targetAccount.Id, banId);
        console.Out.WriteLine($"IP banned '{targetAccount.Username}' (Account {targetAccount.Id}) permanently. IP={ip} BanId={banId} Reason='{reason}'.");

        Kick(targetAccount.Id, characterId, targetAccount.Username);
    }

    private void HandleHardwareBan(InvocationContext ctx, GameStorage.Request db, Account targetAccount, long characterId, string reason) {
        Guid machineId = targetAccount.MachineId;
        if (machineId == Guid.Empty) {
            ctx.Console.Out.WriteLine("Target has no recorded machine id (cannot apply hardware ban).");
            ctx.ExitCode = 1;
            return;
        }
        if (db.GetBanStatus(null, null, machineId).IsBanned) {
            ctx.Console.Out.WriteLine("Hardware already banned.");
            return;
        }
        string details = $"banned_by_id={session.AccountId};banned_by_name={session.PlayerName};machine_id={machineId:N};issued_at={DateTime.UtcNow:O};expires_at=permanent";
        long banId = db.CreateBan(targetAccount.Id, reason, null, details, machineId: machineId);
        LogBan("hardware", targetAccount.Id, banId);
        ctx.Console.Out.WriteLine($"Hardware banned '{targetAccount.Username}' (Account {targetAccount.Id}) permanently. MachineId={machineId} BanId={banId} Reason='{reason}'.");

        Kick(targetAccount.Id, characterId, targetAccount.Username);
    }

    // Who banned whom, by id. The banned address and machine id stay in the ban's row.
    private void LogBan(string type, long accountId, long banId) {
        Logger.Information("Staff account {StaffAccountId} character {StaffCharacterId} banned account {AccountId}: {Type} ban {BanId}",
            session.AccountId, session.CharacterId, accountId, type, banId);
    }

    // The account's online character is kicked, whichever it is (the named one alone left a player on another of the
    // account's characters in the game). The kick runs off the field's thread (GameSession.Kick); the GM is told once
    // the World answers, if it failed.
    private void Kick(long accountId, long characterId, string username) {
        session.Kick(new DisconnectRequest {
            AccountId = accountId,
            CharacterId = characterId,
            Force = true,
        }).ContinueWith(kick => {
            if (kick.Result is not { Success: true }) {
                new GameConsole(session).Out.WriteLine($"Failed to disconnect '{username}'.");
            }
        }, TaskScheduler.Default);
    }
}

public class BanInfoCommand : GameCommand {
    private readonly GameSession session;
    public BanInfoCommand(GameSession session) : base(AdminPermissions.Ban, "baninfo", "Show all active bans for a character.") {
        this.session = session;
        var characterArg = new Argument<string>("character", description: "Target character name.");
        AddArgument(characterArg);
        this.SetHandler<InvocationContext, string>(Handle, characterArg);
    }

    private void Handle(InvocationContext ctx, string characterName) {
        using GameStorage.Request db = session.GameStorage.Context();
        long characterId = db.GetCharacterId(characterName);
        Account? targetAccount = db.GetAccountByCharacterName(characterName);
        if (targetAccount is null || characterId == 0) {
            ctx.Console.Out.WriteLine($"Character '{characterName}' not found.");
            ctx.ExitCode = 1;
            return;
        }

        List<(long Id, string Reason, DateTime ExpiresAt, string? Details, string? IpAddress, Guid? MachineId)> bans = db.ListActiveBans(targetAccount.Id).OrderBy(b => b.ExpiresAt).ToList();
        if (bans.Count == 0) {
            ctx.Console.Out.WriteLine("No active bans found.");
            return;
        }
        foreach ((long Id, string Reason, DateTime ExpiresAt, string? Details, string? IpAddress, Guid? MachineId) ban in bans) {
            Dictionary<string, string> parsed = ParseDetails(ban.Details);
            string expires = ban.ExpiresAt.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
            string issuedBy = parsed.TryGetValue("banned_by_name", out string? byName) ? byName : "?";
            string hwStr = parsed.TryGetValue("machine_id", out string? hwVal) ? $", HW={hwVal}" : string.Empty;
            string ipStr = parsed.TryGetValue("ip", out string? ipVal) ? $", IP={ipVal}" : string.Empty;
            ctx.Console.Out.WriteLine($"ID={ban.Id} Reason='{ban.Reason}' Expires={expires} Issuer={issuedBy}{hwStr}{ipStr}");
        }
    }

    private static Dictionary<string, string> ParseDetails(string? details) {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(details)) return dict;
        foreach (string part in details.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = part[..eq];
            string v = part[(eq + 1)..];
            dict[k] = v;
        }
        return dict;
    }
}

public class UnbanCommand : GameCommand {
    private static ILogger Logger => Log.Logger.ForContext<UnbanCommand>();

    private readonly GameSession session;
    public UnbanCommand(GameSession session) : base(AdminPermissions.Ban, "unban", "Remove bans by ID.") {
        this.session = session;
        var firstId = new Argument<long>("banId", description: "Ban ID to remove (see baninfo)");
        var moreIds = new Argument<long[]>("more", () => [], "Optional additional ban IDs.");
        AddArgument(firstId);
        AddArgument(moreIds);
        this.SetHandler<InvocationContext, long, long[]>(Handle, firstId, moreIds);
    }

    private void Handle(InvocationContext ctx, long first, long[] more) {
        var ids = new List<long> {
            first
        };
        ids.AddRange(more);
        using GameStorage.Request db = session.GameStorage.Context();
        int removed = db.RemoveBansByIds(ids);
        Logger.Information("Staff account {StaffAccountId} character {StaffCharacterId} removed {Count} ban(s) of {BanIds}",
            session.AccountId, session.CharacterId, removed, ids);
        ctx.Console.Out.WriteLine(removed == 0 ? "No bans removed (IDs not found)." : $"Removed {removed} ban record(s).");
    }
}
