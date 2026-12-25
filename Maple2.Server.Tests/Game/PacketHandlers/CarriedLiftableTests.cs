using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A liftable the player carries in a map with plots: the client puts it on a free cell with RequestCube 10 and on a taken
// one with 15 (16 for an attached item), whatever stands there and whose it is (ConfirmPlacement, cubecraft_2.cpp:1007).
// The second got no answer. Refused with the edit's error, for which the client shows a carrier its text of a taken cell
// and keeps the liftable in hand (scenestategame.cpp:10025, :10134). The items are made up.
public class CarriedLiftableTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Item = 30000031, OtherItem = 30000032, Furniture = 50200911;
    private static readonly Vector3B Free = new(3, 4, 1), Taken = new(5, 4, 1);

    private TestGameSession test = null!;
    private PlotCube furniture = null!;
    private GameSession Session => test.Session;
    private FieldManager Field => test.Session.Field!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(Item), TestGameSession.Metadata(OtherItem), TestGameSession.Metadata(Furniture) with {
            Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false),
            Install = new ItemMetadataInstall(true, 0, 0, false, MapAttribute.none),
        });
        test.Start();
        FieldEntryTests.Complete(Field);
        typeof(MapEntityMetadata).GetField("<LiftableTargetBoxes>k__BackingField", Any)!.SetValue(Field.Entities,
            new Dictionary<Vector3B, LiftableTargetBox> { [Free] = new(Vector3.Zero, Vector3.Zero, false, 400) });
        furniture = new PlotCube(TestGameSession.Metadata(Furniture), 77) { Position = Taken, Type = PlotCube.CubeType.Construction };
        Field.Plots[0] = NewPlot(0, 0);
        Field.Plots[1] = NewPlot(1, 990001); // another player's
        Field.Plots[1].Cubes[Taken] = furniture;
        Session.HeldCube = Carried(Item);
        Session.Player.Position = new Vector3B(4, 4, 1); // beside both cells
        test.TakeSent();
    }

    private static Plot NewPlot(int number, long owner) => new(new UgcMapGroup(number, 0, 0, new UgcMapGroup.Cost(0, 0, 0),
        new UgcMapGroup.Cost(0, 0, 0), new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0))) { Number = number, OwnerId = owner };

    private static LiftableCube Carried(int item) => new(new Liftable(item, 1, 60000, 0, 60000, "", "", "", "", false, Vector3.Zero, Vector3.Zero));

    private void Put(byte command, Vector3B cell, int item = Item, float rotation = 90) {
        new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(Session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.Write<Vector3B>(cell);
            writer.WriteInt(item);
            writer.WriteLong(1);
            writer.WriteLong(0);
            writer.WriteBool(false);
            writer.WriteFloat(rotation);
            if (command is 11 or 16) {
                writer.WriteByte(0);
            }
        }));
    }

    private void AssertStillCarried(CubePacket.Edit edit, UgcMapError error) {
        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString),
                Is.EqualTo(new[] { Convert.ToHexString(CubePacket.EditError(edit, error, Session.Player.ObjectId).ToArray()) }));
            Assert.That(Session.HeldCube, Is.InstanceOf<LiftableCube>());
            Assert.That(Field.Plots[1].Cubes.Values, Is.EqualTo(new[] { furniture }));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    [TestCase(15)]
    [TestCase(16)]
    public void OnTheFurnitureOfAPlot_IsRefusedAndStaysInHand(byte command) {
        Put(command, Taken);

        AssertStillCarried(CubePacket.Edit.Replace, UgcMapError.s_ugcmap_create_on_non_empty_area);
        Assert.That(Field.EnumerateLiftables(), Is.Empty);
        // and it goes down on a free cell
        Put(10, Free);
        Assert.Multiple(() => {
            Assert.That(Session.HeldCube, Is.Null);
            Assert.That(Field.Plots[0].Cubes, Does.ContainKey(Free));
            Assert.That(Field.EnumerateLiftables(), Has.Count.EqualTo(1));
        });
    }

    // Another player's liftable standing there is not taken either.
    [TestCase(15, OtherItem)]
    [TestCase(10, Item)]
    public void OnAnotherLiftable_IsRefusedAndBothStay(byte command, int standing) {
        Session.HeldCube = Carried(standing);
        Put(10, Free, standing);
        FieldLiftable lift = Field.EnumerateLiftables().Single();
        Session.HeldCube = Carried(Item);
        test.TakeSent();

        Put(command, Free);

        AssertStillCarried(command == 10 ? CubePacket.Edit.Place : CubePacket.Edit.Replace, UgcMapError.s_ugcmap_create_on_non_empty_area);
        Assert.That(Field.EnumerateLiftables(), Is.EqualTo(new[] { lift }));
        Assert.That(Field.Plots[0].Cubes[Free].ItemId, Is.EqualTo(standing));
    }

    // A place (10, 11) the client does not send for a taken cell: two objects stood in one cell.
    [TestCase(10)]
    [TestCase(11)]
    public void APlaceOnTheFurnitureOfAPlot_IsRefused(byte command) {
        Put(command, Taken);

        AssertStillCarried(CubePacket.Edit.Place, UgcMapError.s_ugcmap_create_on_non_empty_area);
        Assert.That(Field.EnumerateLiftables(), Is.Empty);
    }

    // The put-down counted for the quests of the item the packet names.
    [Test]
    public void AnotherItemThanTheCarriedOne_IsRefused() {
        Put(10, Free, OtherItem);

        AssertStillCarried(CubePacket.Edit.Place, UgcMapError.s_ugcmap_null_cube_item_info);
        Assert.That(Field.EnumerateLiftables(), Is.Empty);
    }

    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    public void ARotationThatIsNoNumber_IsRefused(float rotation) {
        Put(10, Free, rotation: rotation);

        AssertStillCarried(CubePacket.Edit.Place, UgcMapError.s_ugcmap_cant_create_on_place);
    }

    // A home has no plot 0, where put-down liftables are kept.
    [Test]
    public void InAMapWithoutPlaceForLiftables_IsRefused() {
        Field.Plots.TryRemove(0, out _);

        Put(10, Free);

        AssertStillCarried(CubePacket.Edit.Place, UgcMapError.s_ugcmap_cant_create_on_place);
    }

    // The client aims one block ahead of the character. Any cell of the map took the liftable: a target box of a quest
    // from the far end of the map.
    [TestCase(0, 545, 0)]
    [TestCase(400, 400, 0)]
    [TestCase(0, 0, -3000)]
    public void ACellOutOfReach_IsRefused(float x, float y, float z) {
        Session.Player.Position = (Vector3) Free + new Vector3(x, y, z);

        Put(10, Free);

        AssertStillCarried(CubePacket.Edit.Place, UgcMapError.s_ugcmap_cant_create_on_place);
        Assert.That(Field.EnumerateLiftables(), Is.Empty);
    }

    // The farthest cell the client can aim at (256 on the ground, 300 in height), and that far off again with the
    // position the server holds one block behind.
    [TestCase(0, 211, 1)]
    [TestCase(181, 181, 300)]
    [TestCase(287, 287, 300)]
    public void ACellTheClientCanAimAt_TakesTheLiftable(float x, float y, float z) {
        Session.Player.Position = (Vector3) Free + new Vector3(x, y, z);

        Put(10, Free);

        Assert.That(Session.HeldCube, Is.Null);
        Assert.That(Field.EnumerateLiftables(), Has.Count.EqualTo(1));
    }

    // The plot was given up or ran out while the player held a cube.
    [TestCase(10)]
    [TestCase(15)]
    public void ACubeOfTheBuildToolWithoutAPlot_IsAnswered(byte command) {
        Session.HeldCube = new PlotCube(TestGameSession.Metadata(Furniture)) { Type = PlotCube.CubeType.Construction };

        Put(command, Taken, Furniture);

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(CubePacket.EditError(
            command == 10 ? CubePacket.Edit.Place : CubePacket.Edit.Replace, UgcMapError.s_ugcmap_dont_have_ownership, Session.Player.ObjectId).ToArray()) }));
    }
}
