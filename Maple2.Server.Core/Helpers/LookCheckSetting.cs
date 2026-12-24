using Maple2.Model.Game;
using Maple2.Model.Validators;
using Serilog;

namespace Maple2.Server.Core.Helpers;

// Whether a look the client's dialogs do not offer (LookRules) is refused or only logged. A look with a value that is not
// a finite number is always refused: it cannot be stored.
public static class LookCheckSetting {
    // Environment variable: "log" (or "off", "0", "false") only logs what would be refused; anything else, or unset, refuses.
    public const string Option = "MS2_LOOK_CHECKS";

    // At most one line in this time, with the number of looks since the last one.
    private const long LogEveryMs = 10_000;

    private static readonly object LogLock = new();
    private static long nextLog = long.MinValue;
    private static int unlogged;

    public static bool Refuse { get; set; } = Parse(Environment.GetEnvironmentVariable(Option));

    public static bool Parse(string? value) => value?.Trim().ToLowerInvariant() is not ("log" or "off" or "0" or "false");

    /// <summary>Logs a look that is not offered. True when it is to be refused.</summary>
    /// <param name="player">The character's id, or the account's while the character is being made.</param>
    public static bool Refuses(ItemAppearance look, int itemId, long player) => Logged(Refuse || !look.HasFiniteValues(), itemId, player);

    /// <summary>The same for a skin color, named by the item its palette is from.</summary>
    public static bool RefusesSkin(long player) => Logged(Refuse, LookRules.SkinItemId, player);

    private static bool Logged(bool refuse, int itemId, long player) {
        int count = CountForLog(Environment.TickCount64);
        if (count > 0) {
            Log.Warning("Look of item {ItemId} from {Player} is not one the client offers: {Answer}; {Count} since the last line",
                itemId, player, refuse ? "refused" : "taken, only logged", count);
        }
        return refuse;
    }

    // The looks to name in a line now, or 0 while the last line is less than LogEveryMs old.
    private static int CountForLog(long now) {
        lock (LogLock) {
            unlogged++;
            if (now < nextLog) {
                return 0;
            }
            nextLog = now + LogEveryMs;
            int count = unlogged;
            unlogged = 0;
            return count;
        }
    }
}
