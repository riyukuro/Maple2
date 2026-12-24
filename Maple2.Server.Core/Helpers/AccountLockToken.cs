using Maple2.Server.World.Service;
using Serilog;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Core.Helpers;

/// <summary>
/// The tokens a server names its account lock takes with. An ask or a release the World did not answer in time may still
/// be carried out once it goes on; the token is then given back in the background, so no lock stays behind that nobody
/// holds (AccountLocks).
/// </summary>
public static class AccountLockToken {
    // How long the World has to take the token back. A hang past it leaves the lock to its 30 s expiry, and a save in
    // those seconds finds it held elsewhere, which ends its session: long, as the call costs nothing while it waits.
    private static readonly TimeSpan GiveBackWait = TimeSpan.FromHours(1);

    public static long New() => Random.Shared.NextInt64(1, long.MaxValue);

    // On a thread of the pool: a field's thread neither waits nor cuts the deadline to its own.
    public static Task GiveBack(WorldClient world, long accountId, long token) => Task.Run(async () => {
        try {
            await world.ReleaseLockAsync(new LockRequest {
                AccountId = accountId,
                Token = token,
            }, deadline: DateTime.UtcNow + GiveBackWait);
        } catch (Exception ex) {
            // A World that ended holds no lock any more; one that still does not answer lets it expire.
            Log.Warning("Lock token of account {AccountId} not given back: {Error}", accountId, ex.Message);
        }
    });
}
