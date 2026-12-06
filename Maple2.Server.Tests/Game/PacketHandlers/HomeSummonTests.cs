using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// RequestCube 30 as UIHomeSummonDialog::Summon writes it (u8 30, wstr cube id, wstr name) and the only answer the
// client reads for it, ResponseCube 0x47 (int error, scenestategame.cpp:10367).
public class HomeSummonTests {
    private const byte HomeSummon = 30;
    private const byte FunctionCubeErrorCommand = 0x47;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private TestGameSession test = null!;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterHome();
        test.TakeSent();
    }

    // A placed function cube; a summon cube (UseUiFunction Summon) unless summon is false.
    private FieldFunctionInteract Cube(float distance, bool summon = true) {
        var cube = new InteractCube(new Vector3B(1, 0, 0), new FunctionCubeMetadata(50400001, 0, ConfigurableCubeType.None,
            InteractCubeState.Available, InteractCubeControlType.FunctionUI, [], 0, null) { Summon = summon });
        FieldFunctionInteract interact = test.AddFunctionCube(cube);
        interact.Position = session.Player.Position + new Vector3(distance, 0, 0);
        return interact;
    }

    // Another character in the sender's field.
    private readonly Dictionary<FieldPlayer, TestGameSession> guests = [];

    private FieldPlayer Guest(int objectId) {
        var other = new TestGameSession(test.Options);
        other.Start();
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(other.Session.Player, objectId);
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(other.Session.Player, session.Field);
        other.Session.Field = session.Field;
        session.Field!.Players[objectId] = other.Session.Player;
        guests[other.Session.Player] = other;
        return other.Session.Player;
    }

    private void Send(string cubeId, string name) {
        new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(HomeSummon);
            writer.WriteUnicodeString(cubeId);
            writer.WriteUnicodeString(name);
        }));
    }

    // The ResponseCube 0x47 errors sent, in order.
    private List<int> Errors() {
        var errors = new List<int>();
        foreach (byte[] packet in test.TakeSent()) {
            if (TestGameSession.Op(packet) != SendOp.ResponseCube || packet[2] != FunctionCubeErrorCommand) {
                continue;
            }
            errors.Add(new ByteReader(packet, 3).ReadInt());
        }
        return errors;
    }

    [Test]
    public void NoSuchCube_InvalidCube() {
        FieldPlayer guest = Guest(2);
        Send("9_9_9", guest.Value.Character.Name);

        Assert.That(Errors(), Is.EqualTo(new[] { (int) FunctionCubeError.s_function_cube_error_invalid_cube }));
    }

    // Only a summon cube opens the dialog (sub-kind 7, functioncubeobject.cpp:915): a request naming any other
    // function cube of the home moves no one.
    [Test]
    public void NotASummonCube_InvalidCube() {
        FieldFunctionInteract cube = Cube(0, summon: false);
        FieldPlayer guest = Guest(2);
        Send(cube.InteractCube.Id, guest.Value.Character.Name);

        Assert.That(Errors(), Is.EqualTo(new[] { (int) FunctionCubeError.s_function_cube_error_invalid_cube }));
        Assert.That(guests[guest].TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.UserMoveByPortal), Is.Empty);
    }

    [Test]
    public void OutsideAHome_InvalidCube() {
        FieldFunctionInteract cube = Cube(0);
        FieldPlayer guest = Guest(2);
        test.EnterMap(TestGameSession.Map(2000001));
        test.TakeSent();
        Send(cube.InteractCube.Id, guest.Value.Character.Name);

        Assert.That(Errors(), Is.EqualTo(new[] { (int) FunctionCubeError.s_function_cube_error_invalid_cube }));
    }

    [Test]
    public void SenderPastTheReach_InvalidPos() {
        FieldFunctionInteract cube = Cube(HomeSummonRules.Reach + InteractRules.ReachSlack + 1);
        FieldPlayer guest = Guest(2);
        Send(cube.InteractCube.Id, guest.Value.Character.Name);

        Assert.That(Errors(), Is.EqualTo(new[] { (int) FunctionCubeError.s_function_cube_error_invalid_pos }));
    }

    [Test]
    public void NameNotInTheHome_InvalidSummonUser() {
        FieldFunctionInteract cube = Cube(0);
        Guest(2);
        Send(cube.InteractCube.Id, "NobodyHere");

        Assert.That(Errors(), Is.EqualTo(new[] { (int) FunctionCubeError.s_function_cube_error_invalid_summon_user }));
    }

    [Test]
    public void GuestInTheHome_NoError() {
        FieldFunctionInteract cube = Cube(HomeSummonRules.Reach);
        FieldPlayer guest = Guest(2);
        Send(cube.InteractCube.Id, guest.Value.Character.Name);

        Assert.That(Errors(), Is.Empty);
        Assert.That(test.Errors, Is.Empty);
        List<byte[]> moved = guests[guest].TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.UserMoveByPortal).ToList();
        Assert.That(moved, Has.Count.EqualTo(1));
        Assert.That(moved[0], Is.EqualTo(PortalPacket.MoveByPortal(guest, cube.Position, cube.Rotation).ToArray()));
    }

    [Test]
    public void Rules_FirstFailingCheck() {
        Vector3 at = new(100, 200, 300);
        Vector3 far = at + new Vector3(HomeSummonRules.Reach + InteractRules.ReachSlack + 1, 0, 0);
        Assert.Multiple(() => {
            Assert.That(HomeSummonRules.Check(false, far, at, false), Is.EqualTo(FunctionCubeError.s_function_cube_error_invalid_cube));
            Assert.That(HomeSummonRules.Check(true, far, at, false), Is.EqualTo(FunctionCubeError.s_function_cube_error_invalid_pos));
            Assert.That(HomeSummonRules.Check(true, at, at, false), Is.EqualTo(FunctionCubeError.s_function_cube_error_invalid_summon_user));
            Assert.That(HomeSummonRules.Check(true, at, at, true), Is.EqualTo(FunctionCubeError.ok));
        });
    }
}
