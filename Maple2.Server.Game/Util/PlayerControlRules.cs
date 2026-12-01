using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Serilog;

namespace Maple2.Server.Game.Util;

// What the effects a player holds control, as the client takes them for its own player, and the server's watch on the
// requests a stunned player sends. The client is the gate today: a stun effect puts its player in StateStun (state 18,
// 0x12, AdditionalCliList::FUN_1409713b0), which closes its keys; its cast check refuses a silenced skill (answers
// 0x1e and 0x1f); confusionMove turns its move keys and noFly refuses a glide (FUN_140972a00). The server keeps no
// stun state of its own for a player and relays the state the client's UserSync reports. So the server only shows
// what it holds (the GM command cc) and logs a skill cast, an item use or a ride request that comes while the player
// is stunned. Refusing them is off by default (PLAYER_STUN_REFUSES): no KMS2 server refusal of one is known.
public static class PlayerControlRules {
    private static readonly ILogger Logger = Log.Logger.ForContext(typeof(PlayerControlRules));

    // PLAYER_STUN_REFUSES=1 (or true) refuses those requests while the server holds a stun effect on the player;
    // not set, they are only logged.
    public static readonly bool Refuse = Switch(Environment.GetEnvironmentVariable("PLAYER_STUN_REFUSES"));

    public static bool Switch(string? value) => value is not null && (value.Trim() == "1" || value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));

    // The effect ids that control the player (0 for none) and the stun value of the stun one.
    public readonly record struct Held(int StunId, int Stun, int ConfusionId, int SilenceId, int NoFlyId) {
        public bool Stunned => StunId != 0;
    }

    public static Held Of(IEnumerable<Buff> buffs) => Of(buffs.Select(buff => (buff.Metadata, buff.Enabled, buff.Suspended)));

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

    // A request is refused only with the switch on and a stun effect the server holds; the state the client reports
    // alone refuses nothing.
    public static bool Refuses(Held held, bool refuse) => refuse && held.Stunned;

    // A request (a skill cast, an item use, a ride) from the player: logged when the player is stunned, by the state
    // its client last reported or by a stun effect the server holds. True when it is to be refused. The request is a
    // constant name and its id (a skill or item id, 0 for none) and motion point (-1 for none) are written only into
    // the log line, so a request from a player who is not stunned costs no string.
    public static bool Stunned(FieldPlayer player, string request, int id = 0, int motion = -1) => Stunned(player, request, Refuse, id, motion);

    public static bool Stunned(FieldPlayer player, string request, bool refuse, int id = 0, int motion = -1) {
        if (!player.Buffs.Stunned && player.State != ActorState.Stun) {
            return false;
        }
        Held held = Of(player.Buffs.EnumerateBuffs());
        bool refused = Refuses(held, refuse);
        Logger.Information("{Request} {Id} motion {Motion} from {Name} while stunned: state {State} sub {SubState}, stun effect {StunId} (stun {Stun}), {Outcome}",
            request, id, motion, player.Value.Character.Name, player.State, player.SubState, held.StunId, held.Stun, refused ? "refused" : "taken");
        return refused;
    }

    // The lines of the GM command cc.
    public static IEnumerable<string> Describe(string name, ActorState state, ActorSubState subState, Held held, bool refuse) {
        yield return $"{name}: state {state} (0x{(byte) state:X2}), sub {subState} (0x{(byte) subState:X2})";
        yield return held.Stunned
            ? $"stun: {held.StunId} (stun {held.Stun}; the client stands its player in {ActorState.Stun} 0x{(byte) ActorState.Stun:X2}, {StunSubState(held.Stun)} 0x{(byte) StunSubState(held.Stun):X2})"
            : "stun: none";
        yield return $"confusion: {Id(held.ConfusionId)}";
        yield return $"silence: {Id(held.SilenceId)}";
        yield return $"no fly: {Id(held.NoFlyId)}";
        yield return $"requests while stunned: {(refuse ? "refused (PLAYER_STUN_REFUSES on)" : "logged only (PLAYER_STUN_REFUSES off)")}";
    }

    private static string Id(int id) => id != 0 ? id.ToString() : "none";
}
