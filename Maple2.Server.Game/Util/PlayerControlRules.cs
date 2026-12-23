using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Serilog;

namespace Maple2.Server.Game.Util;

// What the effects a player holds control, as the client takes them for its own player, and the server's watch on the
// requests a stunned player sends. The client is the gate today: a stun effect puts its player in StateStun (state 18,
// 0x12, AdditionalCliList::FUN_1409713b0), which closes its keys; its cast check refuses a silenced skill (answers
// 0x1e and 0x1f); confusionMove turns its move keys and noFly refuses a glide (FUN_140972a00). The server keeps no
// stun state of its own for a player and relays the state the client's UserSync reports. The server shows what it holds
// (the GM command cc), logs a skill cast, an item use or a ride request that comes while the player is stunned, and
// refuses the cast (PLAYER_STUN_REFUSES, Refuses). An item use and a ride request are only logged by default: the
// client tests no stun before an item use.
public static class PlayerControlRules {
    private static readonly ILogger Logger = Log.Logger.ForContext(typeof(PlayerControlRules));

    public enum StunMode { LogOnly, Casts, All }

    // PLAYER_STUN_REFUSES: not set refuses a stunned player's casts; 1 (or true) their item uses and ride requests too;
    // 0 (or log, off, false) only logs.
    public static StunMode Mode = ParseStun(Environment.GetEnvironmentVariable("PLAYER_STUN_REFUSES"));

    public static StunMode ParseStun(string? value) => Switch(value) ? StunMode.All
        : value?.Trim().ToLowerInvariant() is "0" or "log" or "off" or "false" ? StunMode.LogOnly : StunMode.Casts;

    // Chosen here, the size of the LagBudget: how long a client may not have heard of a stun yet. And how long before
    // the stun's end by the server's count its own may have ended (its ticks run ahead of the server's by at most 341 ms
    // in KMS2 sessions, ClockRate.CastBoundMs).
    public const long StunHeardMs = LagBudget.CapacityMs;
    public const long StunEndSlackMs = 500;

    public static bool Switch(string? value) => value is not null && (value.Trim() == "1" || value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));

    // The effect ids that control the player (0 for none) and the stun value of the stun one. StunTick and StunEndTick:
    // from when until when the stun runs (of several held, the one a request is judged by: Stuns).
    public readonly record struct Held(int StunId, int Stun, int ConfusionId, int SilenceId, int NoFlyId, long StunTick = 0, long StunEndTick = long.MaxValue) {
        public bool Stunned => StunId != 0;
    }

    public static Held Of(IReadOnlyCollection<Buff> buffs) {
        Held held = Of(buffs.Select(buff => (buff.Metadata, buff.Enabled, buff.Suspended)));
        return held.Stunned ? Stuns(held, buffs).MinBy(stun => stun.StunTick) : held;
    }

    // Each stun held, by itself: one that the client may not have heard of yet and one that is about to end are not one
    // long stun. From when: its start, or the time it was enabled if that came later (Buff.StunSince).
    public static IEnumerable<Held> Stuns(Held held, IEnumerable<Buff> buffs) =>
        buffs.Where(buff => buff.Enabled && buff.Metadata.Property.Stun != 0).Select(buff => held with {
            StunId = buff.Metadata.Id,
            Stun = buff.Metadata.Property.Stun,
            StunTick = Math.Max(buff.StartTick, buff.StunSince),
            // A buff without an end holds none past its start.
            StunEndTick = buff.EndTick > buff.StartTick ? buff.EndTick : long.MaxValue,
        });

    // The stun is the first enabled effect with a nonzero stun value, a suspended one too (FUN_1409713b0 does not
    // skip it). confusionMove, noFly and the skill locks (skillUseDisable, skillUseDisableIDs) count only from an
    // enabled effect that is not suspended (FUN_140972a00 skips both).
    public static Held Of(IEnumerable<(AdditionalEffectMetadata Metadata, bool Enabled, bool Suspended)> buffs) {
        int stunId = 0, stun = 0, confusionId = 0, silenceId = 0, noFlyId = 0;
        foreach ((AdditionalEffectMetadata metadata, bool enabled, bool suspended) in buffs) {
            if (!enabled) {
                continue;
            }
            AdditionalEffectMetadataProperty property = metadata.Property;
            if (stunId == 0 && property.Stun != 0) {
                stunId = metadata.Id;
                stun = property.Stun;
            }
            if (suspended) {
                continue;
            }
            if (confusionId == 0 && property.ConfusionMove) {
                confusionId = metadata.Id;
            }
            if (silenceId == 0 && (property.SkillUseDisableMask != 0 || property.SkillUseDisableIds is { Length: > 0 })) {
                silenceId = metadata.Id;
            }
            if (noFlyId == 0 && property.NoFly) {
                noFlyId = metadata.Id;
            }
        }
        return new Held(stunId, stun, confusionId, silenceId, noFlyId);
    }

    // The stun sub state the client's player takes for a stun value (FUN_1409713b0): 2 and 6 lie (StateStun_LieStart,
    // StateStun_LieKeep for an effect that has already laid it down), 3 freezing, 4 snare, 5 vomit, 7 frozen, 8 stuck,
    // 99 custom, any other value standing.
    public static ActorSubState StunSubState(int stun) => stun switch {
        2 or 6 => ActorSubState.Stun_LieStart,
        3 => ActorSubState.Stun_Freezing,
        4 => ActorSubState.Stun_Snare,
        5 => ActorSubState.Stun_Vomit,
        7 => ActorSubState.Stun_Frozen,
        8 => ActorSubState.Stun_Stuck,
        99 => ActorSubState.Stun_Custom,
        _ => ActorSubState.Stun_Standing,
    };

    // A request is refused only while the server holds a stun effect, and only when the client knows of it (knows: its
    // answer or its state says so, StunWatch), or the stun is held for longer than a packet may take
    // (StunHeardMs). heldUpMs: how long the line held the request up (ClockRate.HeldUp), so what counts is how long the
    // stun was held when it was sent. Not in the last StunEndSlackMs of it, as the client's own may have ended. The
    // state the client reports alone refuses nothing.
    public static bool Refuses(Held held, bool refuse, bool knows, long tick, long heldUpMs = 0) =>
        refuse && held.Stunned && (knows || tick - heldUpMs - held.StunTick > StunHeardMs) && held.StunEndTick - tick > StunEndSlackMs;

    // Whether the client's stun state stops a skill. A skill without a motion changes no state when it is cast
    // (MyPC::vfunc_102 @0x141521fc0 starts the skill state only for a sequence name), and one that takes its item is an
    // item use, which the client does not test for a stun.
    public static bool StunStops(SkillMetadata skill) =>
        skill.Data.Motions.FirstOrDefault() is { } motion && !string.IsNullOrEmpty(motion.MotionProperty.SequenceName)
        && !SkillCastRules.ConsumesItem(skill.Data.Consume.UseItem, skill.Property.MainType, itemConsumed: false, skill.Data.Consume.TakesItem);

    // A request (a skill cast, an item use, a ride) from the player: logged when the player is stunned, by the state
    // its client last reported or by a stun effect the server holds, one line per 10 s. True when it is to be refused. The request is a
    // constant name and its id (a skill or item id, 0 for none) and motion point (-1 for none) are written only into
    // the log line, so a request from a player who is not stunned costs no string.
    public static bool Stunned(FieldPlayer player, string request, int id = 0, int motion = -1) => Stunned(player, request, Mode == StunMode.All, id, motion);

    // A cast. castTick: the tick the client sent with it.
    public static bool CastRefused(FieldPlayer player, SkillRecord record, int castTick) => Stunned(player, "Skill",
        Mode == StunMode.All || Mode == StunMode.Casts && StunStops(record.Metadata), record.SkillId, record.MotionPoint, castTick);

    public static bool Stunned(FieldPlayer player, string request, bool refuse, int id = 0, int motion = -1, int? castTick = null) {
        if (!player.Buffs.Stunned && player.State != ActorState.Stun) {
            return false;
        }
        List<Buff> buffs = BuffManager.CopyFromHandler(player.Buffs.EnumerateBuffs);
        Held held = Of(buffs);
        StunWatch watch = player.Session.Config.StunWatch;
        long tick = player.Field.FieldTick;
        long heldUp = castTick is { } sent ? player.Session.Config.CastClock.HeldUp(sent, tick, SkillCastRules.HeldUpMs) : 0;
        bool reported = player.State == ActorState.Stun, refused = false;
        foreach (Held stun in held.Stunned ? Stuns(held, buffs) : []) {
            bool first = stun.StunTick <= held.StunTick;
            if (Refuses(stun, refuse, watch.Knows(stun.StunTick, reported && first, tick), tick, heldUp)) {
                (held, refused) = (stun, true);
                break;
            }
        }
        if (player.StunLog.Count(tick) is > 0 and int lines) {
            Logger.Information("{Request} {Id} motion {Motion} from character {CharacterId} while stunned: state {State} sub {SubState}, stun effect {StunId} (stun {Stun}) held for {Held} ms, {Outcome} ({Lines} since the last line)",
                request, id, motion, player.Value.Character.Id, player.State, player.SubState, held.StunId, held.Stun, held.Stunned ? tick - held.StunTick : 0, refused ? "refused" : "taken", lines);
        }
        return refused;
    }

    // The lines of the GM command cc.
    public static IEnumerable<string> Describe(string name, ActorState state, ActorSubState subState, Held held, StunMode mode) {
        yield return $"{name}: state {state} (0x{(byte) state:X2}), sub {subState} (0x{(byte) subState:X2})";
        yield return held.Stunned
            ? $"stun: {held.StunId} (stun {held.Stun}; the client stands its player in {ActorState.Stun} 0x{(byte) ActorState.Stun:X2}, {StunSubState(held.Stun)} 0x{(byte) StunSubState(held.Stun):X2})"
            : "stun: none";
        yield return $"confusion: {Id(held.ConfusionId)}";
        yield return $"silence: {Id(held.SilenceId)}";
        yield return $"no fly: {Id(held.NoFlyId)}";
        yield return "requests while stunned: " + mode switch {
            StunMode.All => "casts, item uses and rides refused (PLAYER_STUN_REFUSES on)",
            StunMode.Casts => "casts refused, item uses and rides logged only",
            _ => "logged only (PLAYER_STUN_REFUSES off)",
        };
    }

    private static string Id(int id) => id != 0 ? id.ToString() : "none";
}

// What a session's client is known to have heard of its stuns. When a stun starts the server asks the client for its
// tick (RequestClientTickSync), which CNetworkService answers in any scene with the server's number; packets come in
// their order, so an answer means the client has read the stun. Without this only the time tells (StunHeardMs, and up to
// SkillCastRules.HeldUpMs more by the ticks the client itself sends), which let a client that sends old ticks cast
// through every shorter stun.
public sealed class StunWatch {
    // Chosen here: a cast sent in the frame that read the stun may arrive just after the answer.
    public const long AnswerSlackMs = 300;
    // Chosen here: an ask that is not answered by then was not going to be. Until the client answers one, no time is
    // given to it to hear of a stun.
    public const long UnansweredMs = PlayerControlRules.StunHeardMs + SkillCastRules.HeldUpMs;
    private const int MaxAsks = 16;

    private readonly object mutex = new();
    private readonly List<long> asks = [];
    private long answered = long.MinValue;
    private long answeredAt;
    private long lostAt = long.MinValue;

    // A stun starts for the client. Returns the number to ask it with.
    public int Began(long tick) {
        lock (mutex) {
            if (asks.Count == 0 || asks[^1] != tick) {
                if (asks.Count >= MaxAsks) {
                    asks.RemoveAt(asks.Count - 1);
                }
                asks.Add(tick);
            }
            return unchecked((int) tick);
        }
    }

    // The client's answer: it has read all that was sent before the ask. A number that was not asked says nothing.
    public void Answered(int number, long now) {
        lock (mutex) {
            int index = asks.FindLastIndex(ask => unchecked((int) ask) == number);
            if (index < 0) {
                return;
            }
            answered = asks[index];
            answeredAt = now;
            asks.RemoveRange(0, index + 1);
        }
    }

    // A stun is over: the stun state the client reports may still be that one's.
    public void Ended(long tick) {
        lock (mutex) {
            lostAt = Math.Max(lostAt, tick);
        }
    }

    // Whether the client knows of a stun that started then. reported: it says it stands in the stun state, which can be
    // this stun's only when none ended shortly before it.
    public bool Knows(long since, bool reported, long tick) {
        lock (mutex) {
            return answered >= since && tick - answeredAt > AnswerSlackMs
                || reported && (lostAt == long.MinValue || since - lostAt > PlayerControlRules.StunHeardMs)
                || asks.Count > 0 && tick - asks[0] > UnansweredMs;
        }
    }
}
