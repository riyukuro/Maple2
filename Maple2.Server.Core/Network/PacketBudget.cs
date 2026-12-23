using Maple2.Model.Game;
using Maple2.Server.Core.Constants;

namespace Maple2.Server.Core.Network;

// How many packets one connection may send, on the Login server and on each Game server. Every packet counts, also one
// no handler takes. There are four budgets, so that a lot of one kind never takes from the others: positions, fighting,
// the clock and everything else. Each holds five seconds or more of what an original client sends at the most, for the
// packets of a line that stood still and then come at once.
//
// The numbers come from counts over recorded play (KMS2: 312 sessions, GMS2: 760), each at least three times the most in
// any second and in any five seconds. The original KMS2 client sends a position with each frame in some states, so its
// number follows the frame rate: 270 in a second at the most, 682 in five.
//
// A position over the budget is dropped: the next one follows with the next step. Any other packet is held back until
// the budget has room and is then handled as always, so no request is lost and no window waits for an answer that never
// comes; the client's later packets wait behind it. That bounds it already, so it never ends the connection. A client that
// sends FarOverPositions more positions than its budget gives back, in each second for FarOverSeconds, is disconnected.
public sealed class PacketBudget {
    // Environment variable: "log" only logs what would be dropped, held back or disconnected.
    public const string Option = "MS2_PACKET_RATE";
    public static bool Enforce { get; set; } = !IsLog(Environment.GetEnvironmentVariable(Option));

    public static bool IsLog(string? value) => string.Equals(value?.Trim(), "log", StringComparison.OrdinalIgnoreCase);

    public enum Kind { Position, Fight, Clock, Request }

    public enum Verdict { Handle, Wait, Drop, Disconnect }

    // The packets at once, and the milliseconds until one more. Recorded play, the most in 1 s and in 5 s:
    // positions 270 and 682; fighting 96 and 318; the clock 28 and 29; everything else 30 and 32.
    public static readonly (int Burst, int RefillMs) Position = (5000, 1);
    public static readonly (int Burst, int RefillMs) Fight = (1500, 3);
    public static readonly (int Burst, int RefillMs) Clock = (500, 10);
    public static readonly (int Burst, int RefillMs) Request = (500, 10);

    // The positions over the budget that make a second count as far over: five times what the budget gives back is sent
    // then. A position goes out with a frame at the most, and no client draws that many.
    public const int FarOverPositions = 4000;
    public const int FarOverSeconds = 10;

    private readonly TokenBucket[] buckets = [Bucket(Position), Bucket(Fight), Bucket(Clock), Bucket(Request)];
    // Positions over the budget: the second they are counted in, their number in it, and the seconds before it in a row
    // that were far over. Only the connection's receive thread takes packets.
    private long second;
    private int over;
    private int seconds;

    private static TokenBucket Bucket((int Burst, int RefillMs) limit) => new(limit.Burst, limit.RefillMs);

    // The lines on what is over: the first ones, then one a minute with the count (DropLogLimiter).
    public DropLogLimiter Log { get; } = new();

    public static Kind KindOf(RecvOp op) => op switch {
        RecvOp.UserSync or RecvOp.RideSync or RecvOp.GuideObjectSync => Kind.Position,
        RecvOp.Skill or RecvOp.StateSkill or RecvOp.State or RecvOp.Vibrate or RecvOp.Breakable => Kind.Fight,
        RecvOp.RequestTimeSync or RecvOp.ResponseHeartbeat or RecvOp.Pong => Kind.Clock,
        _ => Kind.Request,
    };

    // Takes one packet of this kind at now (Environment.TickCount64). Wait: not taken, ask again after waitMs.
    public Verdict Take(Kind kind, long now, out long waitMs) {
        if (buckets[(int) kind].TryTake(now, out waitMs)) {
            return Verdict.Handle;
        }
        if (kind != Kind.Position) {
            return Verdict.Wait;
        }
        return FarOver(now) ? Verdict.Disconnect : Verdict.Drop;
    }

    // Counts one position over the budget. True when each of the last FarOverSeconds had far too many.
    private bool FarOver(long now) {
        long current = now / 1000;
        if (current != second) {
            seconds = current == second + 1 && over >= FarOverPositions ? seconds + 1 : 0;
            second = current;
            over = 0;
        }
        over++;
        return seconds >= FarOverSeconds;
    }
}
