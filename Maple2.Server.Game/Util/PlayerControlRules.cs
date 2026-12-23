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
    // from when until when the stuns held run.
    public readonly record struct Held(int StunId, int Stun, int ConfusionId, int SilenceId, int NoFlyId, long StunTick = 0, long StunEndTick = long.MaxValue) {
        public bool Stunned => StunId != 0;
    }

    public static Held Of(IReadOnlyCollection<Buff> buffs) {
        Held held = Of(buffs.Select(buff => (buff.Metadata, buff.Enabled, buff.Suspended)));
        if (!held.Stunned) {
            return held;
        }
        long start = long.MaxValue, end = 0;
        foreach (Buff buff in buffs) {
            if (buff.Enabled && buff.Metadata.Property.Stun != 0) {
                start = Math.Min(start, buff.StartTick);
                // A buff without an end holds none past its start.
                end = Math.Max(end, buff.EndTick > buff.StartTick ? buff.EndTick : long.MaxValue);
            }
        }
        return held with { StunTick = start, StunEndTick = end };
    }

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

    // A request is refused only while the server holds a stun effect, and only when the client knows of it: it last
    // reported the stun state itself (its packets come in order), or the stun is held for longer than a packet may take
    // (StunHeardMs). heldUpMs: how long the line held the request up (ClockRate.HeldUp), so what counts is how long the
    // stun was held when it was sent. Not in the last StunEndSlackMs of it, as the client's own may have ended. The
    // state the client reports alone refuses nothing.
    public static bool Refuses(Held held, bool refuse, bool reported, long tick, long heldUpMs = 0) =>
        refuse && held.Stunned && (reported || tick - heldUpMs - held.StunTick > StunHeardMs) && held.StunEndTick - tick > StunEndSlackMs;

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
        Held held = Of(BuffManager.CopyFromHandler(player.Buffs.EnumerateBuffs));
        long tick = player.Field.FieldTick;
        long heldUp = castTick is { } sent ? player.Session.Config.CastClock.HeldUp(sent, tick, SkillCastRules.HeldUpMs) : 0;
        bool refused = Refuses(held, refuse, player.State == ActorState.Stun, tick, heldUp);
        if (player.StunLog.Count(tick) is > 0 and int lines) {
            Logger.Information("{Request} {Id} motion {Motion} from {Name} while stunned: state {State} sub {SubState}, stun effect {StunId} (stun {Stun}) held for {Held} ms, {Outcome} ({Lines} since the last line)",
                request, id, motion, player.Value.Character.Name, player.State, player.SubState, held.StunId, held.Stun, held.Stunned ? tick - held.StunTick : 0, refused ? "refused" : "taken", lines);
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
