using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Channel.Service;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// The plot changes another channel sends (ChannelService.UpdateFieldPlot) as the field here shows them: a cube placed,
// replaced, rotated or removed on the plot (UpdateBlock), a plot forfeited or run out (UpdatePlot), and a home's
// architect scores. Each runs on the field's thread (FieldPlotThreadTests); the field's players get the client's cube
// packets. The cube item and its db row are made up.
public class FieldPlotUpdateTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int PlotNumber = 1;
    private const int CubeItemId = 50100000;
    private const int DoorItemId = 50100001; // a door to the owner's home
    private const long OwnerId = 4000;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private FieldManager field = null!;
    private ChannelService channel = null!;
    private Plot plot = null!;

    [SetUp]
    public void Channel() {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(CubeItemId), Door);
        test.Start();
        field = session.Field!;
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        var factory = (FieldManager.Factory) RuntimeHelpers.GetUninitializedObject(typeof(FieldManager.Factory));
        void Set(string name, object value) => typeof(FieldManager.Factory).GetField(name, Any)!.SetValue(factory, value);
        Set("mapLocks", new ConcurrentDictionary<int, SemaphoreSlim>());
        Set("fields", new ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>> {
            [field.MapId] = new ConcurrentDictionary<int, FieldManager> { [0] = field },
        });
        Set("homes", new ConcurrentDictionary<long, HomeFieldManager>());
        Set("<ServerTableMetadata>k__BackingField", test.ServerTableMetadata);
        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        typeof(GameServer).GetField("fieldFactory", Any)!.SetValue(server, factory);
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, new ConcurrentDictionary<long, GameSession> { [session.CharacterId] = session });
        channel = new ChannelService(server, null!, test.Storage, null!, null!, null!);
        plot = new Plot(new UgcMapGroup(PlotNumber, 0, 0, new UgcMapGroup.Cost(0, 0, 0), new UgcMapGroup.Cost(0, 0, 0),
            new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0))) { Number = PlotNumber, MapId = field.MapId };
        field.Plots[PlotNumber] = plot;
        test.TakeSent();
    }

    private void Update(FieldPlotRequest request) {
        request.IgnoreChannel = -1;
        request.MapId = field.MapId;
        request.PlotNumber = PlotNumber;
        channel.UpdateFieldPlot(request, null!);
        field.RunFieldActions();
    }

    private void Block(FieldPlotRequest.Types.UpdateBlock block) => Update(new FieldPlotRequest { UpdateBlock = block });

    // The cube row the other channel saved, as GameStorage keeps it.
    private PlotCube Saved(Vector3B position, ItemMetadata? item = null, InteractCube? interact = null) {
        using GameStorage.Request db = test.Storage.Context();
        var info = new PlotInfo(new UgcMapGroup(PlotNumber, 0, 0, new UgcMapGroup.Cost(0, 0, 0), new UgcMapGroup.Cost(0, 0, 0),
            new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0))) { Id = 77, MapId = field.MapId, Number = PlotNumber };
        var cube = new PlotCube(item ?? TestGameSession.Metadata(CubeItemId)) {
            Position = position, Type = PlotCube.CubeType.Construction, Interact = interact,
        };
        return db.CreateCube(info, cube) ?? throw new InvalidOperationException("cube row not created");
    }

    private PlotCube Placed(Vector3B position, float rotation = 0) {
        var cube = new PlotCube(TestGameSession.Metadata(CubeItemId), 900 + position.X) {
            Position = position, Rotation = rotation, Type = PlotCube.CubeType.Construction,
        };
        plot.Cubes[position] = cube;
        return cube;
    }

    private static ItemMetadata Door => TestGameSession.Metadata(DoorItemId) with {
        Install = new ItemMetadataInstall(true, 0, 0, IndoorPortal: true, MapAttribute.none),
    };

    // A door home as the load of the map puts it on the plot, with its portal.
    private FieldPortal PlacedDoor(Vector3B position) {
        plot.OwnerId = OwnerId;
        var cube = new PlotCube(Door, 900 + position.X) { Position = position, Type = PlotCube.CubeType.Construction };
        plot.Cubes[position] = cube;
        return field.SpawnFieldToHomePortal(cube, OwnerId)!;
    }

    private string[] Sent() => test.TakeSent().Select(Convert.ToHexString).ToArray();

    private static string Hex(Maple2.PacketLib.Tools.ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    [Test]
    public void Add_PlacesTheSavedCubeOnThePlot() {
        var position = new Vector3B(1, 2, 3);
        PlotCube saved = Saved(position);

        Block(new FieldPlotRequest.Types.UpdateBlock { BlockUid = saved.Id, Add = new() });

        PlotCube cube = plot.Cubes[position];
        Assert.Multiple(() => {
            Assert.That(cube.Id, Is.EqualTo(saved.Id));
            Assert.That(cube.PlotId, Is.EqualTo(PlotNumber));
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(CubePacket.PlaceCube(field.FieldActor.ObjectId, plot, cube)) }));
        });
    }

    // The owner or a helper can be building on this channel: the change waits for the plot's edit lock.
    [TestCase("add")]
    [TestCase("replace")]
    [TestCase("remove")]
    [TestCase("rotate")]
    public void AChange_WaitsForAnEditOfThePlot(string change) {
        var position = new Vector3B(1, 2, 3);
        PlotCube? there = change == "add" ? null : Placed(position);
        var block = new FieldPlotRequest.Types.UpdateBlock { X = position.X, Y = position.Y, Z = position.Z };
        switch (change) {
            case "add":
                block.BlockUid = Saved(position).Id;
                block.Add = new();
                break;
            case "replace":
                block.BlockUid = Saved(position).Id;
                block.Replace = new();
                break;
            case "remove":
                block.Remove = new();
                break;
            default:
                block.Rotate = new() { Clockwise = true };
                break;
        }

        Task update;
        lock (plot.EditLock) {
            update = Task.Run(() => Block(block));
            Assert.That(update.Wait(200), Is.False, "the plot is being edited");
            Assert.That(plot.Cubes.GetValueOrDefault(position), Is.SameAs(there));
            Assert.That(there?.Rotation ?? 0, Is.Zero);
        }
        Assert.That(update.Wait(TimeSpan.FromSeconds(10)), Is.True);
        Assert.Multiple(() => {
            Assert.That(plot.Cubes.ContainsKey(position), Is.EqualTo(change != "remove"));
            Assert.That(test.TakeSent(), Is.Not.Empty);
        });
    }

    // An add onto a taken spot keeps the cube there.
    [Test]
    public void Add_OntoATakenSpot_KeepsTheCubeThere() {
        var position = new Vector3B(1, 2, 3);
        PlotCube there = Placed(position);
        PlotCube saved = Saved(position);

        Block(new FieldPlotRequest.Types.UpdateBlock { BlockUid = saved.Id, Add = new() });

        Assert.That(plot.Cubes[position], Is.SameAs(there));
        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void Replace_PutsTheSavedCubeInTheOldOnesPlace() {
        var position = new Vector3B(1, 2, 3);
        Placed(position);
        PlotCube saved = Saved(position);

        Block(new FieldPlotRequest.Types.UpdateBlock { BlockUid = saved.Id, Replace = new() });

        PlotCube cube = plot.Cubes[position];
        Assert.Multiple(() => {
            Assert.That(cube.Id, Is.EqualTo(saved.Id));
            Assert.That(plot.Cubes, Has.Count.EqualTo(1));
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(CubePacket.ReplaceCube(field.FieldActor.ObjectId, cube)) }));
        });
    }

    // A cube row gone from the db (deleted again before this channel got the change) is not placed.
    [Test]
    public void Add_OfACubeNotSaved_PlacesNothing() {
        Block(new FieldPlotRequest.Types.UpdateBlock { BlockUid = 123456, Add = new() });

        Assert.That(plot.Cubes, Is.Empty);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    [TestCase(true, 270f)]
    [TestCase(false, 90f)]
    public void Rotate_TurnsTheCube(bool clockwise, float rotation) {
        var position = new Vector3B(1, 2, 3);
        PlotCube cube = Placed(position);

        Block(new FieldPlotRequest.Types.UpdateBlock {
            X = position.X, Y = position.Y, Z = position.Z, Rotate = new FieldPlotRequest.Types.UpdateBlock.Types.Rotate { Clockwise = clockwise },
        });

        Assert.That(cube.Rotation, Is.EqualTo(rotation));
        Assert.That(Sent(), Is.EqualTo(new[] { Hex(CubePacket.RotateCube(field.FieldActor.ObjectId, cube)) }));
    }

    [Test]
    public void Rotate_OrRemove_AnEmptySpot_ChangesNothing() {
        Block(new FieldPlotRequest.Types.UpdateBlock { X = 4, Y = 4, Z = 4, Rotate = new() });
        Block(new FieldPlotRequest.Types.UpdateBlock { X = 4, Y = 4, Z = 4, Remove = new() });

        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void Remove_TakesTheCubeOffAndTellsTheField() {
        var position = new Vector3B(1, 2, 3);
        Placed(position);

        Block(new FieldPlotRequest.Types.UpdateBlock { X = position.X, Y = position.Y, Z = position.Z, Remove = new() });

        Assert.That(plot.Cubes, Is.Empty);
        Assert.That(Sent(), Is.EqualTo(new[] { Hex(CubePacket.RemoveCube(field.FieldActor.ObjectId, position)) }));
    }

    // The door to the owner's home is a portal of the field: it comes and goes with its cube on every channel.
    [Test]
    public void Add_OfADoorHome_MakesItsPortal() {
        var position = new Vector3B(1, 2, 3);
        plot.OwnerId = OwnerId;

        Block(new FieldPlotRequest.Types.UpdateBlock { BlockUid = Saved(position, Door).Id, Add = new() });

        Assert.That(field.GetPortals(), Has.Count.EqualTo(1));
        FieldPortal portal = field.GetPortals().Single();
        Assert.Multiple(() => {
            Assert.That(portal.Value.Type, Is.EqualTo(PortalType.FieldToHome));
            Assert.That(portal.HomeId, Is.EqualTo(OwnerId));
            Assert.That(Sent(), Is.EqualTo(new[] {
                Hex(PortalPacket.Add(portal)),
                Hex(CubePacket.PlaceCube(field.FieldActor.ObjectId, plot, plot.Cubes[position])),
            }));
        });
    }

    // Only its own portal goes: a neighbour's door stays, and so does a portal cube that leads to the owner's home.
    [Test]
    public void Remove_OfADoorHome_TakesItsPortal() {
        var position = new Vector3B(1, 2, 3);
        FieldPortal toTheOwner = field.SpawnPortal(new Portal(500, Constant.DefaultHomeMapId, -1, PortalType.InHome, PortalActionType.Interact,
            new Vector3(450, 600, 150), Vector3.Zero, new Vector3(75, 75, 75), 0, 0, true, false, true));
        toTheOwner.HomeId = OwnerId;
        FieldPortal door = PlacedDoor(position);
        FieldPortal neighbours = field.SpawnFieldToHomePortal(new PlotCube(Door, 5) { Position = new Vector3B(9, 9, 3), Type = PlotCube.CubeType.Construction }, OwnerId + 1)!;
        test.TakeSent();

        Block(new FieldPlotRequest.Types.UpdateBlock { X = position.X, Y = position.Y, Z = position.Z, Remove = new() });

        Assert.That(field.GetPortals(), Is.EquivalentTo(new[] { toTheOwner, neighbours }));
        Assert.That(Sent(), Is.EqualTo(new[] {
            Hex(PortalPacket.Remove(door.Value.Id)),
            Hex(CubePacket.RemoveCube(field.FieldActor.ObjectId, position)),
        }));
    }

    [Test]
    public void Replace_OfOrByADoorHome_ChangesThePortalWithTheCube([Values] bool wasDoor, [Values] bool isDoor) {
        var position = new Vector3B(1, 2, 3);
        plot.OwnerId = OwnerId;
        FieldPortal? old = null;
        if (wasDoor) {
            old = PlacedDoor(position);
        } else {
            Placed(position);
        }
        test.TakeSent();

        Block(new FieldPlotRequest.Types.UpdateBlock { BlockUid = Saved(position, isDoor ? Door : null).Id, Replace = new() });

        Assert.That(field.GetPortals(), Has.Count.EqualTo(isDoor ? 1 : 0));
        var expected = new List<string>();
        if (old != null) {
            Assert.That(field.GetPortals(), Does.Not.Contain(old));
            expected.Add(Hex(PortalPacket.Remove(old.Value.Id)));
        }
        if (isDoor) {
            expected.Add(Hex(PortalPacket.Add(field.GetPortals().Single())));
        }
        expected.Add(Hex(CubePacket.ReplaceCube(field.FieldActor.ObjectId, plot.Cubes[position])));
        Assert.That(Sent(), Is.EqualTo(expected));
    }

    // The portal of a portal cube goes with it too.
    [Test]
    public void RemoveOrReplace_OfAPortalCube_TakesItsPortal([Values] bool replace) {
        var position = new Vector3B(1, 2, 3);
        PlotCube cube = Placed(position);
        cube.Interact = new InteractCube(position, new FunctionCubeMetadata(CubeItemId, 0, ConfigurableCubeType.UGCPortal,
            InteractCubeState.Available, InteractCubeControlType.None, [], 0, null));
        Assert.That(field.SpawnCubePortal(cube), Is.Not.Null);

        Block(replace
            ? new FieldPlotRequest.Types.UpdateBlock { BlockUid = Saved(position).Id, Replace = new() }
            : new FieldPlotRequest.Types.UpdateBlock { X = position.X, Y = position.Y, Z = position.Z, Remove = new() });

        Assert.That(field.GetPortals(), Is.Empty);
    }

    private const int NoticeItemId = 50100002;

    // A portal or a notice cube on the plot and in its row, and what the function data says of it.
    private PlotCube PlacedFunction(Vector3B position, bool portal) {
        int itemId = portal ? Constant.InteriorPortalCubeId : NoticeItemId;
        var function = new FunctionCubeMetadata(itemId, 0, portal ? ConfigurableCubeType.UGCPortal : ConfigurableCubeType.UGCNotice,
            InteractCubeState.Available, InteractCubeControlType.None, [], 0, null);
        var functions = (IDictionary<int, FunctionCubeMetadata>) typeof(FunctionCubeMetadataStorage)
            .GetField("FunctionCubeMetadata", Any)!.GetValue(session.FunctionCubeMetadata)!;
        functions[itemId] = function;
        typeof(GameStorage).GetField("functionCubeMetadata", Any)!.SetValue(test.Storage, session.FunctionCubeMetadata);
        ItemMetadata item = TestGameSession.Metadata(itemId) with {
            Install = new ItemMetadataInstall(true, 0, itemId, false, MapAttribute.none),
        };
        test.Register(item);
        using GameStorage.Request db = test.Storage.Context();
        PlotCube cube = db.GetCube(Saved(position, item, new InteractCube(position, function)).Id)!;
        Assert.That(cube.Interact, Is.Not.Null);
        plot.Cubes[position] = cube;
        return cube;
    }

    private void StoreElsewhere(PlotCube cube, Action<InteractCube> change) {
        using GameStorage.Request db = test.Storage.Context();
        PlotCube other = db.GetCube(cube.Id)!;
        change(other.Interact!);
        Assert.That(db.SetCubeSettings(other), Is.True);
    }

    // A notice changed on another channel comes as a replace of the cube by itself: the cube here stays and takes the
    // text, and the players get the notice, not a new cube.
    [Test]
    public void Replace_OfANoticeByItself_TakesItsSettings() {
        var position = new Vector3B(1, 2, 3);
        PlotCube cube = PlacedFunction(position, portal: false);
        StoreElsewhere(cube, interact => (interact.NoticeSettings!.Notice, interact.NoticeSettings.Distance) = ("hello", 3));

        Block(new FieldPlotRequest.Types.UpdateBlock { BlockUid = cube.Id, Replace = new() });

        Assert.Multiple(() => {
            Assert.That(plot.Cubes[position], Is.SameAs(cube));
            Assert.That(cube.Interact!.NoticeSettings!.Notice, Is.EqualTo("hello"));
            Assert.That(cube.Interact.NoticeSettings.Distance, Is.EqualTo(3));
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(HomeActionPacket.SendCubeNoticeSettings(cube, editing: false)) }));
        });
    }

    // A portal's settings do too: its portal here is made again with them, once, also when the change comes twice.
    [Test]
    public void Replace_OfAPortalCubeByItself_MakesItsPortalAgain() {
        var position = new Vector3B(1, 2, 3);
        PlotCube cube = PlacedFunction(position, portal: true);
        FieldPortal old = field.SpawnCubePortal(cube)!;
        StoreElsewhere(cube, interact => {
            interact.PortalSettings!.PortalName = "gate";
            interact.PortalSettings.Method = PortalActionType.Touch;
            interact.PortalSettings.Destination = CubePortalDestination.SelectedMap;
            interact.PortalSettings.DestinationTarget = "2000001";
        });
        test.TakeSent();

        Block(new FieldPlotRequest.Types.UpdateBlock { BlockUid = cube.Id, Replace = new() });

        FieldPortal portal = field.GetPortals().Single();
        Assert.Multiple(() => {
            Assert.That(plot.Cubes[position], Is.SameAs(cube));
            Assert.That(cube.Interact!.PortalSettings!.PortalName, Is.EqualTo("gate"));
            Assert.That(cube.Interact.PortalSettings.PortalObjectId, Is.EqualTo(portal.ObjectId));
            Assert.That((portal.Value.TargetMapId, portal.Value.ActionType), Is.EqualTo((2000001, PortalActionType.Touch)));
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(PortalPacket.Remove(old.Value.Id)), Hex(PortalPacket.Add(portal)) }));
        });

        Block(new FieldPlotRequest.Types.UpdateBlock { BlockUid = cube.Id, Replace = new() });
        Assert.That(field.GetPortals(), Has.Count.EqualTo(1));
    }

    // The load of the map makes the portals of the plot's portal cubes, as a home's does, besides the door home.
    [Test]
    public void TheLoadOfAPlot_MakesThePortalsOfItsCubes() {
        plot.OwnerId = OwnerId;
        PlotCube cube = PlacedFunction(new Vector3B(1, 2, 3), portal: true);
        plot.Cubes[new Vector3B(2, 2, 3)] = new PlotCube(Door, 902) { Position = new Vector3B(2, 2, 3), Type = PlotCube.CubeType.Construction };
        field.Plots.Clear();

        field.AddLoadedPlot(plot);

        Assert.Multiple(() => {
            Assert.That(field.Plots[PlotNumber], Is.SameAs(plot));
            Assert.That(field.GetPortals().Select(portal => portal.Value.Type), Is.EquivalentTo(new[] { PortalType.InHome, PortalType.FieldToHome }));
            Assert.That(field.GetPortals().Select(portal => portal.ObjectId), Does.Contain(cube.Interact!.PortalSettings!.PortalObjectId));
        });
    }

    // A change for a plot this field does not have, or a block change of no kind, is dropped.
    [Test]
    public void Block_OnAnUnknownPlotOrOfNoKind_ChangesNothing() {
        var position = new Vector3B(1, 2, 3);
        Placed(position);
        field.Plots.Remove(PlotNumber, out _);

        Block(new FieldPlotRequest.Types.UpdateBlock { X = position.X, Y = position.Y, Z = position.Z, Remove = new() });
        field.Plots[PlotNumber] = plot;
        Block(new FieldPlotRequest.Types.UpdateBlock { X = position.X, Y = position.Y, Z = position.Z });

        Assert.That(plot.Cubes, Has.Count.EqualTo(1));
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // A forfeit (the World's expiry job, or the owner's forfeit on another channel): the plot's cubes leave the field,
    // the plots are read again, and the plot's forfeit is shown.
    [Test]
    public void Forfeit_TakesTheCubesOffAndReloadsThePlots() {
        var position = new Vector3B(1, 2, 3);
        Placed(position);

        Update(new FieldPlotRequest { UpdatePlot = new FieldPlotRequest.Types.UpdatePlot { Forfeit = true } });

        string[] sent = Sent();
        Assert.Multiple(() => {
            Assert.That(sent.First(), Is.EqualTo(Hex(CubePacket.RemoveCube(field.FieldActor.ObjectId, position))));
            Assert.That(sent.Last(), Is.EqualTo(Hex(CubePacket.ForfeitPlot(field.Plots[PlotNumber]))));
            Assert.That(sent, Has.Length.EqualTo(5), "the cube's removal, the plots' owners, states and expiries, the forfeit");
        });
    }

    // The owner online here gets the expiry notice and loses its outside plot, on its own thread.
    [Test]
    public void Forfeit_OfAnOnlineOwner_TakesThePlotOffItsSession() {
        Update(new FieldPlotRequest { UpdatePlot = new FieldPlotRequest.Types.UpdatePlot { Forfeit = true, AccountId = session.AccountId } });
        session.RunPlayerActionsAtEntry();
        test.RunFieldQueue();

        Assert.That(session.Housing.GetFieldPlot(), Is.Null);
        Assert.That(Sent(), Does.Contain(Hex(CubePacket.ConfirmForfeitPlot(field.MapId, PlotNumber, CubePacket.ForfeitExpired))));
    }

    // An owner not on this channel only has the field's plots read again.
    [Test]
    public void Update_OfAnOwnerNotHere_OnlyReloadsThePlots() {
        Update(new FieldPlotRequest { UpdatePlot = new FieldPlotRequest.Types.UpdatePlot { AccountId = session.AccountId + 100 } });

        Assert.That(test.TakeSentOps(), Has.Count.GreaterThanOrEqualTo(3));
        Assert.That(plot.Cubes, Is.Empty);
    }

    // A home's new architect scores reach its owner online here.
    [Test]
    public void ArchitectScore_ReachesTheOwner() {
        Update(new FieldPlotRequest {
            ArchitectScore = new FieldPlotRequest.Types.ArchitectScore { OwnerId = session.AccountId, Current = 3, Total = 40 },
        });

        Assert.That(session.Player.Value.Home.CurrentArchitectScore, Is.EqualTo(3));
        Assert.That(session.Player.Value.Home.ArchitectScore, Is.EqualTo(40));
    }
}
