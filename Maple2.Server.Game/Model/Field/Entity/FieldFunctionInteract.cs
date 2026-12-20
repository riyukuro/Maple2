using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;

namespace Maple2.Server.Game.Model;

public class FieldFunctionInteract : FieldEntity<FunctionCubeMetadata> {
    public readonly InteractCube InteractCube;
    public readonly long CubeId;
    // The item id of the placed furniture (the code of the controller condition).
    public int ItemId { get; init; }
    // The number of the plot the cube is placed in (null without one): a nest is the pet of that plot's owner.
    public int? PlotNumber { get; init; }

    private long NextUpdateTick { get; set; }

    public FieldFunctionInteract(FieldManager field, int objectId, InteractCube interactCube, long cubeId) : base(field, objectId, interactCube.Metadata) {
        InteractCube = interactCube;
        NextUpdateTick = Field.FieldTick + Value.AutoStateChangeTime;
        CubeId = cubeId;
    }

    public override void Update(long tickCount) {
        lock (InteractCube) {
            // A FunctionUI cube's state is its holder's: the use takes it to 2 and the close, a second use or the
            // holder's leave give it back to its default 1. Sent to 2 here at its first update, it read as in use by
            // nobody, and each use's reply came after a state 1 update, so the client never opened its dialog.
            if (InteractCube.Metadata.ControlType is InteractCubeControlType.Notice or InteractCubeControlType.FunctionUI) {
                return;
            }
            if (tickCount < NextUpdateTick) {
                return;
            }

            // A gathering cube (farm, breeding) taken by its use gives itself back as available once its time is up.
            if (InteractCube.Metadata.ControlType is InteractCubeControlType.Farming or InteractCubeControlType.Breeding) {
                if (InteractCube.State is InteractCubeState.Available or InteractCubeState.None) {
                    return;
                }
                InteractCube.State = InteractCubeState.Available;
                Field.Broadcast(FunctionCubePacket.UpdateFunctionCube(InteractCube));
                return;
            }

            // Every other cube changes on its own only along its AutoStateChange pair (from the first state to the
            // second, 1 to 0 on every timed switch). The official server sends one update per use and no other, so a
            // cube without a pair stays in the state its use gave it: a placed door opened by a use stayed open there,
            // and here went on to state 2 on the next tick, which put its box solid again at once.
            if (Value.AutoStateChange.Length != 2 || (int) InteractCube.State != Value.AutoStateChange[0]) {
                return;
            }

            InteractCube.State = (InteractCubeState) Value.AutoStateChange[1];
            if (InteractCube.State == Value.DefaultState) {
                InteractCube.InteractingCharacterId = 0;
            }
            Field.Broadcast(FunctionCubePacket.UpdateFunctionCube(InteractCube));
        }
    }

    // A use that took the cube to a new state starts the time of its change.
    public void StateSet() {
        lock (InteractCube) {
            NextUpdateTick = Field.FieldTick + Value.AutoStateChangeTime;
        }
    }

    public bool Use() {
        lock (InteractCube) {
            if (InteractCube.State is not InteractCubeState.Available) {
                return false;
            }

            InteractCube.State = InteractCubeState.InUse;
            NextUpdateTick = Field.FieldTick + Value.AutoStateChangeTime;
            return true;
        }
    }
}
