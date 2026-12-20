using Maple2.Model.Enum;

namespace Maple2.Server.Game.Util;

// The state a use takes a function cube to from its default state.
public static class FunctionCubeUseRule {
    // A FunctionUI cube (a bank, the trigger tool, a cube sub scene, the home password and summon) opens its dialog only
    // in its second state (2, or its move 5): CFunctionCubeService's use reply calls OpenSubKindDialog
    // (functioncubeobject.cpp:2440-2443), which returns unless FUN_14122e6d0 (functioncubeobject.cpp:464-467) finds
    // state 2 or 5. Every FunctionUI cube of the data has DefaultState 1 and its open sequences on the second state
    // (60000001: SecondIngSeq Opening_A, SecondSeq Opened_A).
    // A cube that starts in state 1 (every ride, OpenWeb 90000001, the SpawnNPC cubes) is taken to 2 the same way: taken
    // to 1 it would hold the state its default already has and refuse every use. A switch toggles between its two
    // states, so a switch that starts at 1 (the jump, targeted jump and music inhibitors) goes 1, 0, 1. Any other cube is
    // taken to 1.
    public static InteractCubeState TakenState(InteractCubeControlType type, InteractCubeState defaultState) {
        if (type == InteractCubeControlType.FunctionUI) {
            return InteractCubeState.Available;
        }
        if (type == InteractCubeControlType.Switch) {
            return defaultState == InteractCubeState.None ? InteractCubeState.InUse : InteractCubeState.None;
        }
        return defaultState == InteractCubeState.InUse ? InteractCubeState.Available : InteractCubeState.InUse;
    }

    // The use reply's flag (FunctionCube 6): set while the cube is in its taken state.
    public static bool IsTaken(InteractCubeControlType type, InteractCubeState state, InteractCubeState defaultState) =>
        state == TakenState(type, defaultState);
}
