using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Manager;

// A placed function cube's state record (FunctionCube 0x004D mode 3) follows the cube's place (ResponseCube). The
// client reads a state record only for a cube it has or has pending (CFunctionCubeService::ReadCubeState,
// functioncubeobject.cpp:2603-2625): the record sent first was dropped, so a placed nest showed its pet's growth only at
// the next field entry. The item and function cube ids are made up.
public class FunctionCubePlaceOrderTests {
    private const int CubeItem = 50800021;
    private const int FunctionCubeId = 50800022;

    private static ItemMetadata Furniture(int id) => TestGameSession.Metadata(id) with {
        Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false),
        Install = new ItemMetadataInstall(true, 0, FunctionCubeId, false, MapAttribute.none),
    };

    private static (TestGameSession Test, GameSession Session, ItemMetadata Metadata) StartInBuiltHome(bool mannequin = false) {
        var test = new TestGameSession();
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        test.SetTable(new FurnishingShopTable(new Dictionary<int, FurnishingShopTable.Entry>()));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry>()));
        ItemMetadata metadata = Furniture(CubeItem);
        test.Register(metadata);
        GameSession session = test.Start();
        var cubes = (Dictionary<int, FunctionCubeMetadata>) typeof(FunctionCubeMetadataStorage)
            .GetField("FunctionCubeMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.FunctionCubeMetadata)!;
        cubes[FunctionCubeId] = new FunctionCubeMetadata(FunctionCubeId, 0, ConfigurableCubeType.None, InteractCubeState.Available,
            InteractCubeControlType.None, [], 0, null) {
            FittingDoll = mannequin ? new FunctionCubeMetadata.FittingDollData(Gender.Male, 0) : null,
        };
        // The cube row read back after the place takes its interact from the storage's function cubes.
        typeof(GameStorage).GetField("functionCubeMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Storage, session.FunctionCubeMetadata);
        session.Housing.InitNewHome("home", null);
        session.Player.Value.Home.SetArea(5);
        session.Player.Value.Home.SetHeight(4);
        test.EnterHome();
        return (test, session, metadata);
    }

    [Test]
    public void Place_SendsTheCubeBeforeItsStateRecord() {
        (TestGameSession test, GameSession session, ItemMetadata metadata) = StartInBuiltHome();
        long uid = session.Item.Furnishing.AddCube(new Maple2.Model.Game.Item(metadata));
        var held = new PlotCube(metadata, uid) { Type = PlotCube.CubeType.Default };
        session.HeldCube = held;
        test.TakeSent();

        session.Field!.PlaceCube(session, held, new Vector3B(-4, -4, 1), 0);

        List<SendOp> ops = test.TakeSent().Select(TestGameSession.Op)
            .Where(op => op is SendOp.ResponseCube or SendOp.FunctionCube).ToList();
        Assert.That(ops, Is.EqualTo(new[] { SendOp.ResponseCube, SendOp.FunctionCube }));
    }

    // A mannequin's doll (FittingDoll 0x007B mode 0) goes before its cube: the client crashed now and then on a cube
    // that came first (FieldManager.ShowPlacedCube).
    [TestCase(false)]
    [TestCase(true)]
    public void Place_SendsAMannequinsDollBeforeTheCube(bool replace) {
        (TestGameSession test, GameSession session, ItemMetadata metadata) = StartInBuiltHome(mannequin: true);
        FieldInfo dolls = typeof(FieldManager).GetField("fittingDolls", BindingFlags.Instance | BindingFlags.NonPublic)!;
        dolls.SetValue(session.Field, Activator.CreateInstance(dolls.FieldType)); // the test's field is made without it
        long uid = session.Item.Furnishing.AddCube(new Maple2.Model.Game.Item(metadata));
        var position = new Vector3B(-4, -4, 1);
        session.HeldCube = new PlotCube(metadata, uid) { Type = PlotCube.CubeType.Default };
        if (replace) {
            session.Field!.PlaceCube(session, session.HeldCube, position, 0);
            ItemMetadata second = Furniture(CubeItem + 2);
            test.Register(second);
            uid = session.Item.Furnishing.AddCube(new Maple2.Model.Game.Item(second));
            session.HeldCube = new PlotCube(second, uid) { Type = PlotCube.CubeType.Default };
        }
        test.TakeSent();

        if (replace) {
            new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(15); // replace
                writer.Write<Vector3B>(position);
                writer.WriteInt(session.HeldCube.ItemId);
                writer.WriteLong(uid);
                writer.WriteLong(); // expiry
                writer.WriteBool(false); // no own design
                writer.WriteFloat(0);
            }));
        } else {
            session.Field!.PlaceCube(session, session.HeldCube, position, 0);
        }

        List<byte[]> sent = test.TakeSent();
        List<SendOp> ops = sent.Select(TestGameSession.Op).Where(op => op is SendOp.ResponseCube or SendOp.FunctionCube or SendOp.FittingDoll).ToList();
        SendOp[] shown = [SendOp.FittingDoll, SendOp.ResponseCube, SendOp.FunctionCube];
        Assert.That(ops, Is.EqualTo(replace ? [SendOp.FittingDoll, .. shown] : shown)); // first the replaced one's doll goes
    }
}
