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
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The build tool beside a liftable. The rules are the same in a home, which stands in here for a plot of a residential
// map: the only maps with both. The items are made up.
public class LiftableBuildTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Item = 30000031, Furniture = 50430011;
    private static readonly Vector3B Cell = new(-1, -1, 0), Beside = new(-2, -1, 0);

    private TestGameSession test = null!;
    private ItemMetadata furniture = null!;
    private Plot plot = null!;
    private GameSession Session => test.Session;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        test.SetTable(new FurnishingShopTable(new Dictionary<int, FurnishingShopTable.Entry>()));
        furniture = TestGameSession.Metadata(Furniture, slotMax: 5) with {
            Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false),
            Install = new ItemMetadataInstall(true, 0, 0, false, MapAttribute.none),
        };
        test.Register(TestGameSession.Metadata(Item), furniture);
        test.Start();
        Session.Housing.InitNewHome("home", null);
        Session.Player.Value.Home.SetArea(5);
        Session.Player.Value.Home.SetHeight(4);
        plot = test.EnterHome();
        FieldInfo liftables = typeof(FieldManager).GetField("fieldLiftables", Any)!;
        if (liftables.GetValue(Session.Field) == null) {
            liftables.SetValue(Session.Field, Activator.CreateInstance(liftables.FieldType));
        }
        test.TakeSent();
    }

    private static Liftable Lift() => new(Item, 1, 60000, 0, 60000, "", "", "", "", false, Vector3.Zero, Vector3.Zero);

    // The home windows ask for the build mode whatever the character carries (uihomeinfodialog.cpp:627): the tool's cube
    // took the liftable's place, and the liftable was gone.
    [Test]
    public void TheBuildModeWithALiftableInHand_LeavesItThere() {
        var carried = new LiftableCube(Lift());
        Session.HeldCube = carried;

        new SetCraftModeHandler().Handle(Session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteBool(true);
            writer.WriteInt(Furniture);
            writer.WriteLong(0);
            writer.WriteLong(0);
            writer.WriteBool(false);
        }));

        Assert.Multiple(() => {
            Assert.That(Session.HeldCube, Is.SameAs(carried));
            Assert.That(Session.GuideObject, Is.Null);
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    // A put-down liftable is no cube of the plot, so the plot found its cell free.
    [TestCase(false)]
    [TestCase(true)]
    public void AFurnitureOnAPutDownLiftable_IsRefused(bool replace) {
        Assert.That(Session.Field!.AddLiftable($"4_{Cell.ConvertToInt()}", Lift()), Is.Not.Null);

        Assert.That(Place(Cell, replace), Is.False);
        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(CubePacket.EditError(
                replace ? CubePacket.Edit.Replace : CubePacket.Edit.Place, UgcMapError.s_ugcmap_create_on_non_empty_area, Session.Player.ObjectId).ToArray()) }));
            Assert.That(plot.Cubes, Does.Not.ContainKey(Cell));
        });
        Assert.That(Place(Beside, false), Is.True);
    }

    private bool Place(Vector3B cell, bool replace) {
        var cube = new PlotCube(furniture, Session.Item.Furnishing.AddCube(Furniture)) { Type = PlotCube.CubeType.Construction };
        test.TakeSent();
        return Session.Housing.TryPlaceCube(cube, plot, furniture, cell, 0, out _, isReplace: replace, byPlayer: true);
    }
}
