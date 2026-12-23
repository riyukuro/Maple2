using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Ingest;

// The positions recorded clients sent the original server, through this server's move check (MoveWindow) as a session
// runs it, over a good line and over bad ones. Line kinds of the rows: F file; N new sync number; E field entry;
// Y the server moved the player; A move speed; U mount or dismount; C a cast; H a hit on the player; M positions.
public static class RecordedMoves {
    public static readonly string[] Lines = ["none", "200 ms", "500 ms", "0 to 500 ms", "stalls of 1.5 s", "stalls of 3 s", "stalls of 5 s",
        "stalls of 10 s", "stalls of 15 s", "two stalls of 5 s in a row", "two stalls of 10 s in a row", "bursts of 0.7 s", "bursts of 1.5 s, 200 ms late"];

    // The time a line of play waits on its way to the server, by the time it was sent.
    public static Func<long, long> Line(string name) {
        var random = new Random(1535);
        return name switch {
            "none" => _ => 0,
            "200 ms" => _ => 200,
            "500 ms" => _ => 500,
            "0 to 500 ms" => _ => random.Next(0, 501),
            // Every 20 s (30 s) nothing gets through for the time named.
            "stalls of 1.5 s" => t => Math.Max(0, 1500 - t % 20_000),
            "stalls of 3 s" => t => Math.Max(0, 3000 - t % 20_000),
            "stalls of 5 s" => t => Math.Max(0, 5000 - t % 30_000),
            "stalls of 10 s" => t => Math.Max(0, 10_000 - t % 40_000),
            "stalls of 15 s" => t => Math.Max(0, 15_000 - t % 60_000),
            // The line comes back for 1 s between the two.
            "two stalls of 5 s in a row" => t => TwoStalls(t % 40_000, 5000),
            "two stalls of 10 s in a row" => t => TwoStalls(t % 60_000, 10_000),
            // A phone's line: what was sent waits and comes at once, again and again.
            "bursts of 0.7 s" => t => 700 - t % 700,
            "bursts of 1.5 s, 200 ms late" => t => 1700 - t % 1500,
            _ => throw new ArgumentOutOfRangeException(name),
        };

        static long TwoStalls(long t, long length) => t < length ? length - t : t < length + 1000 ? 0 : Math.Max(0, 2 * length + 1000 - t);
    }

    // The rows do not name the map object a player stood on: the fastest of them.
    private const float ObjectSpeed = 1100f;

    // What the data says of a skill's way, a hit's push and a ride's bound.
    public interface IData {
        float CastDistance(int skillId, short level, byte motion);
        (int Type, float Distance, float Duration)? Push(int skillId, short level, int motion, int attack);
        float RideBound(int rideId);
        float RidePerSecond(int rideId);
    }

    public sealed record Finding(int File, long Time, string Kind, Vector3 From, Vector3 To, int State, bool Ride, float Bound);

    public sealed class Result {
        public float LeastBudget = float.MaxValue; // the least left, in units
        public string LeastAt = "";
        public int Positions, Files, FilesLeftOut, OldNumbers, BeforeEntry, Held, Dropped;
        public readonly List<Finding> Found = [];
        public readonly List<Finding> Logged = [];
    }

    public static Result Replay(IReadOnlyList<string[]> rows, string line, IData data) {
        var result = new Result();
        Func<long, long> delay = Line(line);
        const long start = 10_000_000;
        var window = new MoveWindow();
        var climb = new ClimbWatch();
        var lag = new LagBudget();
        var clock = new ClockRate(ClockRate.SyncBoundMs);
        int file = 0, ride = 0, state = 0;
        long arrived = 0, numberAt = 0, speed = 100;
        byte number = 0;
        // The entry to a field: this server takes no position until the client answers it. The first one is there, or the
        // landing the client starts with (state 4, sub state 134), but for one it sent when the entry was on its way.
        Vector3 entry = default;
        long entryUntil = 0;
        Vector3 position = default;
        // A file without the original server's packets does not say where the player entered a field.
        var known = new HashSet<string>();
        string name = "";
        foreach (string[] f in rows) {
            if (f[0] == "F") name = f[1];
            if (f[0] == "E") known.Add(name);
        }
        bool skipped = false;
        foreach (string[] f in rows) {
            if (f[0] == "F") {
                skipped = !known.Contains(f[1]);
                result.Files += skipped ? 0 : 1;
                result.FilesLeftOut += skipped ? 1 : 0;
                file = Int(f[1]);
                (climb, window, lag, clock) = (new ClimbWatch(), new MoveWindow(), new LagBudget(), new ClockRate(ClockRate.SyncBoundMs));
                (ride, state, arrived, numberAt, number, speed, entryUntil) = (0, 0, 0, 0, 0, 100, 0);
                continue;
            }
            if (skipped) {
                continue;
            }
            long sent = long.Parse(f[1], CultureInfo.InvariantCulture);
            // The packets of one connection arrive in their order.
            long now = arrived = Math.Max(arrived, start + sent + (f[0] is "M" or "C" or "U" ? delay(sent) : 0));
            switch (f[0]) {
                case "N":
                    (number, numberAt) = ((byte) Int(f[2]), now);
                    // This server sends a revived player to its place with a move (PortalPacket.MoveByPortal).
                    if (state == (int) ActorState.Dead) {
                        window.ServerMoved(now);
                    }
                    break;
                case "E":
                    window = new MoveWindow();
                    window.Entered(now);
                    climb = new ClimbWatch();
                    entry = new Vector3(Int(f[4]), Int(f[5]), Int(f[6]));
                    entryUntil = now + 10_000;
                    break;
                case "Y":
                    window.ServerMoved(now, new Vector3(Int(f[2]), Int(f[3]), Int(f[4])));
                    break;
                case "A" when f[2] == "14":
                    speed = long.Parse(f[3], CultureInfo.InvariantCulture);
                    break;
                case "U":
                    ride = f[2] == "0" ? Int(f[3]) : 0;
                    break;
                case "H":
                    if (data.Push(Int(f[3]), (short) Int(f[4]), Int(f[5]), Int(f[6])) is { } push) {
                        // The rows do not say where the hit was: type 4 goes all the way there.
                        window.Allow(MoveRules.PushDistance(push.Type, push.Distance, 0), now, (long) (push.Duration * 1000));
                    }
                    break;
                case "C" when f[2].StartsWith("00", StringComparison.Ordinal): {
                    byte[] cast = Convert.FromHexString(f[2]);
                    window.Allow(data.CastDistance(BitConverter.ToInt32(cast, 13), BitConverter.ToInt16(cast, 17), cast[19]), now);
                    break;
                }
                // Some files start with packets sent twice and out of order.
                case "M" when sent < 1000:
                    break;
                case "M": {
                    byte received = (byte) Int(f[3]);
                    if (!SyncNumberRules.Accepts(received, number, now, numberAt)) {
                        result.OldNumbers++;
                        break;
                    }
                    float bound = MoveRules.FootMaxDistance(speed);
                    if (ride != 0 || f[2] == "1") {
                        bound = Math.Max(bound, data.RideBound(ride));
                    }
                    foreach (string record in f[4].Split(';')) {
                        string[] r = record.Split(',');
                        int tick = Int(r[0]);
                        position = new Vector3(Int(r[1]), Int(r[2]), Int(r[3]));
                        state = Int(r[4]);
                        if (now < entryUntil && MoveRules.TooFar(entry, position, 1000) && !(state == (int) ActorState.Land && r[5] == "134" && now > entryUntil - 9_700)) {
                            result.BeforeEntry++;
                            continue;
                        }
                        entryUntil = 0;
                        result.Positions++;
                        clock.Add(tick, now);
                        if (state is (int) ActorState.Hold or (int) ActorState.GrabTarget && r[7] != "0") {
                            // The npc's place is not in the rows: taken as next to it.
                            result.Held++;
                            climb.Clear();
                            if (window.GoesWith(1, now)) {
                                window.Carried(tick, position, now, 1);
                                continue;
                            }
                            // The first place there is measured (MoveCheck.Takes).
                            float reach = state == (int) ActorState.GrabTarget ? 0 : MoveRules.FootPerSecond(ActorState.Hold, speed);
                            if (window.Add(tick, position, now, lag, clock.IsFast(now), bound, reach) is { } let) {
                                result.Found.Add(new Finding(file, sent, "hold", let, position, state, false, bound));
                            }
                            window.Carried(tick, position, now, 1);
                            continue;
                        }
                        float perSecond = MoveRules.FootPerSecond((ActorState) state, speed) + (r[8] != "0" ? ObjectSpeed * MoveRules.BudgetSlack : 0);
                        if (ride != 0 || f[2] == "1") {
                            perSecond = Math.Max(perSecond, data.RidePerSecond(ride));
                        }
                        bool moved = window.MovedByServer(now);
                        if (window.Add(tick, position, now, lag, clock.IsFast(now), bound, perSecond) is { } from) {
                            result.Found.Add(new Finding(file, sent, window.OverBudget ? "budget" : "far", from, position, state, f[2] == "1", bound));
                        }
                        if (window.Elsewhere) {
                            result.Dropped++;
                        }
                        // The checks that only log (MoveCheck.Watch); the walls are not known here.
                        if (MoveRules.Climbs((ActorState) state) || ride != 0 || f[2] == "1" || r[8] != "0" || moved) {
                            climb.Clear();
                        } else if (climb.Add(tick, position.Z, now) is { } rise) {
                            result.Logged.Add(new Finding(file, sent, $"climb {rise}", default, position, state, false, 0));
                        }
                        if (window.LongStepFrom is { } step) {
                            result.Logged.Add(new Finding(file, sent, "long step", step, position, state, f[2] == "1", 0));
                        }
                        if (window.BudgetLeft is > 0 and var left && left < result.LeastBudget) {
                            result.LeastBudget = left;
                            result.LeastAt = $"file {file} at {sent}, state {state}";
                        }
                    }
                    break;
                }
            }
        }
        return result;

        static int Int(string value) => (int) long.Parse(value, CultureInfo.InvariantCulture);
    }
}
