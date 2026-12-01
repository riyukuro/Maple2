using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Serilog;

namespace Maple2.Server.Game.Util;

// The client's cast check refuses some casts on what only the client holds, and the server takes them as they come:
// - a skill with a sequence while its player falls (CSkillSystem::FUN_141769b70, skillslot.cpp:3010-3033; the rise of
//   a jump and three main types are let through);
// - any skill while its player is grabbed (state 0x2b) or plays an instrument (state 0x2f) (MyPC::FUN_141525580,
//   mypc.cpp:2436-2441);
// - a disableWater skill on water (mypc.cpp:2492).
// An honest client sends none of them. With SKILL_GATE_LOG=1 (or true) the server logs a cast it takes while the state
// its client last reported says one of them applies, so a live test can tell an honest client from a forged one. Off by
// default; nothing is refused. The cube states and the glide's ground rule are not watched: the server holds neither
// the cube kind under the player nor the ground height under a glide.
public static class SkillGateWatch {
    public static ILogger Logger = Log.Logger.ForContext(typeof(SkillGateWatch));

    public static bool On = PlayerControlRules.Switch(Environment.GetEnvironmentVariable("SKILL_GATE_LOG"));

    // The client gates a cast in this state would have stopped; empty for none.
    public static List<string> Gates(ActorState state, SkillMetadata skill) {
        var gates = new List<string>();
        switch (state) {
            // Main types 7, 12 and 13 map to the states the falling check lets through (SkillData::FUN_1407e9bd0,
            // skilloverlapcompare.cpp:965-979: 0x1e, 0x20, 0x1d).
            case ActorState.Fall when !string.IsNullOrEmpty(skill.Data.Motions.FirstOrDefault()?.MotionProperty.SequenceName)
                                      && skill.Property.MainType is not (7 or 12 or 13):
                gates.Add("falling");
                break;
            case ActorState.GrabTarget:
                gates.Add("grabbed");
                break;
            case ActorState.PlayInstrument:
                gates.Add("instrument");
                break;
            case ActorState.Swim or ActorState.SwimDash when skill.Property.DisableWater:
                gates.Add("disableWater on water");
                break;
        }
        return gates;
    }

    // Logs a taken cast that one of the gates would have stopped, with the switch on.
    public static void Watch(FieldPlayer player, SkillRecord record) {
        if (!On) {
            return;
        }
        List<string> gates = Gates(player.State, record.Metadata);
        if (gates.Count > 0) {
            Logger.Information("Cast taken that the client's check refuses ({Gates}), state {State}: {Record}", string.Join(", ", gates), player.State, record);
        }
    }
}
