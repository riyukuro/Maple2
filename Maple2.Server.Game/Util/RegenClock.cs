using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Game.Util;

/// <summary>
/// When a player's next regen tick is due, per regenerating stat (health, spirit, stamina).
/// A tick is due once its interval (at least <see cref="Constant.MinStatIntervalTick"/>) has passed since the last
/// tick. The ticks stay on the interval grid: a tick seen late by the field update does not move the next one, so
/// the period is the interval itself and not the interval plus one field update. After a pause of two intervals or
/// more (the stat was full) the grid starts again at the tick that is taken; spirit keeps its grid (see below).
/// A hit restarts the wait: the next tick comes a wait tick plus one interval after the hit. For health
/// (RecoveryHPWaitTick 1000) that is +10 every 3.0 s, the first tick 4.0 s after any hit, and none while the player is
/// hit at least every 4 s. For stamina (RecoveryEPWaitTick 1000) the first refill comes 1.5 s after a use, then every
/// 500 ms.
/// Casting does not restart the health wait, and a spirit cost holds nothing.
/// Spirit keeps its grid while it is full: KMS2 sends a spirit tick at full spirit too, so a cost made at full
/// spirit gets its first refill at the next tick of the running grid, from 0 to one interval later, and never at
/// once (<see cref="Resume"/>).
/// </summary>
public sealed class RegenClock {
    private readonly Dictionary<BasicAttribute, long> lastTick = new();

    /// <summary>The stat was hit or used at <paramref name="tick"/>: hold its regen for <paramref name="waitTick"/> on top of one interval.</summary>
    public void Hit(BasicAttribute attribute, long tick, int waitTick) {
        lastTick[attribute] = tick + waitTick;
    }

    /// <summary>
    /// The stat drops below full again at <paramref name="tick"/> (it was full, so no tick was taken since the last
    /// one): move its last tick to the latest grid tick at or before <paramref name="tick"/>, so the next tick is the
    /// next one of a grid that kept running while the stat was full. Grid ticks that passed while it was full are not
    /// owed: they refilled nothing. A drop within one interval of the last tick keeps it. A stat that never ticked runs
    /// on the grid from 0.
    /// </summary>
    public void Resume(BasicAttribute attribute, long tick, long interval) {
        lastTick.TryGetValue(attribute, out long last);
        long period = Math.Max(interval, Constant.MinStatIntervalTick);
        if (tick - last < period) {
            return;
        }
        lastTick[attribute] = last + (tick - last) / period * period;
    }

    /// <summary>Whether a regen tick is due at <paramref name="tick"/>; if so, the tick is taken and the next one is due one interval after this one was due.</summary>
    public bool TryTick(BasicAttribute attribute, long tick, long interval) {
        lastTick.TryGetValue(attribute, out long last);
        long period = Math.Max(interval, Constant.MinStatIntervalTick);
        if (tick - last < period) {
            return false;
        }
        long due = last + period;
        lastTick[attribute] = tick - due < period ? due : tick;
        return true;
    }
}
