using System;
using System.Linq;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;

namespace Maple2.Server.Tests.Game;

// A placed farm plot in use goes back to Available AutoStateChangeTime after its use, and the field is shown the
// change; a cube in use cannot be used again. Any other cube changes on its own only along its AutoStateChange pair;
// a cube without one (a door, a seat) stays in the state its use gave it. A notice cube never changes on its own.
public class FieldFunctionInteractTests {
    private const int ChangeTime = 5000;

    private TestGameSession test = null!;

    [SetUp]
    public void Field() {
        test = new TestGameSession();
        test.Start();
        test.TakeSent();
    }

    private FieldFunctionInteract CubeOf(InteractCubeControlType control, InteractCubeState state, int[]? change = null, InteractCubeState defaultState = InteractCubeState.Available) {
        var metadata = new FunctionCubeMetadata(50400001, 0, default, defaultState, control, change ?? [], ChangeTime, null);
        var cube = new InteractCube(new Vector3B(1, 2, 3), metadata) { State = state };
        return new FieldFunctionInteract(test.Session.Field!, 77, cube, 9001);
    }

    private static string Hex(Maple2.PacketLib.Tools.ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    [Test]
    public void AUse_PutsTheCubeInUse_AndASecondUseIsRefused() {
        FieldFunctionInteract cube = CubeOf(InteractCubeControlType.Farming, InteractCubeState.Available, [1, 0]);

        Assert.That(cube.Use(), Is.True);
        Assert.That(cube.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        Assert.That(cube.Use(), Is.False);
    }

    [Test]
    public void ACubeInUse_IsAvailableAgainAfterItsChangeTime() {
        FieldFunctionInteract cube = CubeOf(InteractCubeControlType.Farming, InteractCubeState.Available, [1, 0]);
        cube.Use();
        long used = test.Session.Field!.FieldTick;

        cube.Update(used + ChangeTime - 1);
        Assert.That(cube.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        Assert.That(test.TakeSent(), Is.Empty);

        cube.Update(used + ChangeTime);
        Assert.That(cube.InteractCube.State, Is.EqualTo(InteractCubeState.Available));
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(FunctionCubePacket.UpdateFunctionCube(cube.InteractCube)) }));
    }

    // An available cube, a cube of no state, and a notice cube stay as they are.
    [TestCase(InteractCubeControlType.Switch, InteractCubeState.Available)]
    [TestCase(InteractCubeControlType.Switch, InteractCubeState.None)]
    [TestCase(InteractCubeControlType.Notice, InteractCubeState.InUse)]
    // A switch or a seat a use took to its first state, with no pair to change along, stays there (a cage door, a seat).
    [TestCase(InteractCubeControlType.Switch, InteractCubeState.InUse)]
    [TestCase(InteractCubeControlType.Ride, InteractCubeState.InUse)]
    public void Update_LeavesTheCube(InteractCubeControlType control, InteractCubeState state) {
        FieldFunctionInteract cube = CubeOf(control, state);

        cube.Update(long.MaxValue);

        Assert.That(cube.InteractCube.State, Is.EqualTo(state));
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // A timed switch (the 1-to-0 pair of the lamp furnishings) goes to the pair's second state once its time is up.
    [Test]
    public void ASwitchWithAPair_GoesToItsSecondStateAfterItsTime() {
        FieldFunctionInteract cube = CubeOf(InteractCubeControlType.Switch, InteractCubeState.InUse, [1, 0], InteractCubeState.None);
        cube.InteractCube.InteractingCharacterId = 5;
        cube.StateSet();
        long used = test.Session.Field!.FieldTick;

        cube.Update(used + ChangeTime - 1);
        Assert.That(cube.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        Assert.That(test.TakeSent(), Is.Empty);

        cube.Update(used + ChangeTime);
        Assert.That(cube.InteractCube.State, Is.EqualTo(InteractCubeState.None));
        Assert.That(cube.InteractCube.InteractingCharacterId, Is.EqualTo(0));
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(FunctionCubePacket.UpdateFunctionCube(cube.InteractCube)) }));

        cube.Update(used + ChangeTime * 2);
        Assert.That(test.TakeSent(), Is.Empty);
    }
}
