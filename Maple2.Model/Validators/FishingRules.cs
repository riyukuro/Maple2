namespace Maple2.Model.Validators;

// Fishing 0x0073 mode 8 (catch): u8 result. The client sends 1 once the bite tick the server gave it
// in the start answer has passed (or the result of the reel game after that), one catch per cast.
// The server decided at the start whether the fish bites and when: a catch is only a success when
// that cast had a bite and its tick has come.
public static class FishingRules {
    // The client's casting bar runs for the time in the tile (CFishingManager::FUN_140cdd1f0): the fishing time every
    // fish has in the KR table, less what the rod takes off.
    public const int FishingTicks = 15000;

    // A bite comes at this share of the bar, in percent: 19 bites of KMS2 and GMS2 came at 30 to 84 of a 15 s and an
    // 8 s bar, spread evenly.
    public const int BiteFromPercent = 30;
    public const int BiteToPercent = 85;

    public static int BarTicks(int rodReduceTicks) {
        return Math.Max(1, FishingTicks - Math.Max(0, rodReduceTicks));
    }

    // The ticks from the start of a cast to its end: inside the bar when the fish bites, the whole bar when it does not
    // (8 of 8 misses of KMS2 and GMS2). The client then sends result 0 at the empty bar and result 1 at the tick.
    public static int CastTicks(int barTicks, bool bite, Random random) {
        if (!bite) {
            return barTicks;
        }
        return random.Next((int) ((long) barTicks * BiteFromPercent / 100), (int) ((long) barTicks * BiteToPercent / 100) + 1);
    }

    // Room for the gap between the client's server clock and the field's tick.
    public const int BiteSlackTicks = 1000;

    // Fishing start: whether this cast opens the reel game. Decided anew for every cast, from this cast's
    // bite and roll only, so the start answer never promises a game to a cast whose fish does not bite.
    public static bool IsFightGame(bool bite, bool autoFish, int roll, int fightChance) {
        return bite && !autoFish && roll < fightChance;
    }

    // A result 0 on a cast without the reel game is the casting bar running out before the bite tick: the client
    // sends result 1 right after (CFishingManager::Update) and KMS2 answers that one alone.
    public static bool IsIgnoredResult(bool clientSuccess, bool fightGame) {
        return !clientSuccess && !fightGame;
    }

    public static bool IsCatch(bool clientSuccess, bool bite, long nowTick, long biteTick) {
        return clientSuccess && bite && nowTick >= biteTick - BiteSlackTicks;
    }

    // The reel game's bar runs this long from the bite tick (CFishingManager::Update), and the client reports a win
    // only when the bar has run out.
    public const int FightTicks = 5000;
    // Room for a client clock ahead of the field's tick and for the game window ending the bar a little early.
    public const int FightSlackTicks = 2000;

    // Whether a won reel game came sooner after the bite than the game lasts.
    public static bool IsFightTooShort(long nowTick, long biteTick) {
        return nowTick < biteTick + FightTicks - FightSlackTicks;
    }

    // Fishing 0x0073 mode 10 (auto fishing off): the client keeps the auto flag of the last catch answer (mode 8) and
    // recasts and uses bait by itself while it is on. When the last AutoFish buff ends while the player fishes, mode 10 with 0 turns
    // the flag off at once. The start of the buff is the client's own: CFishingManager::OnNotifyChangeBuff recasts
    // when a buff of event type 1 is added, so the server sends nothing then (a mode 10 with 1 would cast twice).
    // Chosen here: mode 10 at the buff's end (no client code or data says when the server sends it).
    public static bool AutoFishEndNotice(bool removedAutoFish, bool stillAutoFish, bool fishing) {
        return removedAutoFish && !stillAutoFish && fishing;
    }
}
