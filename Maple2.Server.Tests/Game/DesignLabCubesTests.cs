using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Autofac;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.DebugGraphics;
using Maple2.Server.Game.Util;
using Maple2.Tools.Extensions;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// The cube layer of a design lab room: place, replace, turn and remove a cube by the room's script (the layer's calls,
// the /designlab cube commands) and by its owner's build tool; cells x -49..24, y -48..25, z 0..23 without the start
// floor, at most 4000 cubes; a fill is one LoadCubes; a player entering gets the layer; no item moves; no layer
// outside a lab room; emptied by Play (Clear) and when the room closes.
public class DesignLabCubesTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Cube = 50100001, OtherCube = 50100002, Plain = 20000001, Portal = 50100003, Maid = 50100004;

    private static ItemMetadata Furnishing(int id, bool portal = false, int maid = 0) => TestGameSession.Metadata(id) with {
        Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false, MaidId: maid),
        Install = new ItemMetadataInstall(true, 0, 0, portal, MapAttribute.none),
    };

    private static readonly Dictionary<int, ItemMetadata> Items = new[] {
        Furnishing(Cube), Furnishing(OtherCube), TestGameSession.Metadata(Plain), Furnishing(Portal, portal: true), Furnishing(Maid, maid: 11000001),
        Furnishing(Constant.PortalEntryId),
    }.ToDictionary(item => item.Id);

    private readonly List<byte[]> sent = [];

    private DesignLabCubes Layer() {
        sent.Clear();
        return new DesignLabCubes(id => Items.GetValueOrDefault(id), packet => sent.Add(packet.ToArray()));
    }

    private static string Hex(ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    #region layer
    [Test]
    public void Place_PutsTheCubeAndSendsIt() {
        DesignLabCubes layer = Layer();

        DesignLabCubes.Result result = layer.Place(Cube, 3, -7, 2, 90, 15, out PlotCube? cube);

        Assert.Multiple(() => {
            Assert.That(result, Is.EqualTo(DesignLabCubes.Result.Placed));
            Assert.That(cube!.ItemId, Is.EqualTo(Cube));
            Assert.That(cube.Position, Is.EqualTo(new Vector3B(3, -7, 2)));
            Assert.That(cube.Rotation, Is.EqualTo(90));
            Assert.That(layer.HandleAt(3, -7, 2), Is.EqualTo(cube.Id));
            Assert.That(layer.Count, Is.EqualTo(1));
            Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(CubePacket.PlaceCube(15, cube)) }));
        });
    }

    [Test]
    public void Place_OnATakenCell_IsRefused_ReplaceSwapsIt() {
        DesignLabCubes layer = Layer();
        layer.Place(Cube, 1, 1, 1, 0, 0, out PlotCube? first);
        sent.Clear();

        DesignLabCubes.Result taken = layer.Place(OtherCube, 1, 1, 1, 0, 0, out PlotCube? none);
        List<byte[]> afterTaken = sent.ToList();
        DesignLabCubes.Result replaced = layer.Place(OtherCube, 1, 1, 1, 0, 0, out PlotCube? second, replace: true);

        Assert.Multiple(() => {
            Assert.That(taken, Is.EqualTo(DesignLabCubes.Result.Taken));
            Assert.That(none, Is.Null);
            Assert.That(afterTaken, Is.Empty);
            Assert.That(replaced, Is.EqualTo(DesignLabCubes.Result.Replaced));
            Assert.That(second!.ItemId, Is.EqualTo(OtherCube));
            Assert.That(second.Id, Is.Not.EqualTo(first!.Id));
            Assert.That(layer.HandleAt(1, 1, 1), Is.EqualTo(second.Id));
            Assert.That(layer.Remove(first.Id, 0), Is.False, "the replaced cube's handle is dead");
            Assert.That(layer.Count, Is.EqualTo(1));
            Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(CubePacket.ReplaceCube(0, second)) }));
        });
    }

    [Test]
    public void Replace_OfAnEmptyCell_IsRefused() {
        DesignLabCubes layer = Layer();

        Assert.That(layer.Place(Cube, 1, 1, 1, 0, 0, out _, replace: true), Is.EqualTo(DesignLabCubes.Result.Empty));
        Assert.That(layer.Count, Is.Zero);
        Assert.That(sent, Is.Empty);
    }

    [Test]
    public void Remove_ByHandleAndByCell_AHandleDiesWithItsCube() {
        DesignLabCubes layer = Layer();
        layer.Place(Cube, 1, 1, 1, 0, 0, out PlotCube? a);
        layer.Place(Cube, 2, 1, 1, 0, 0, out PlotCube? b);
        sent.Clear();

        bool removedA = layer.Remove(a!.Id, 4);
        bool again = layer.Remove(a.Id, 4);
        DesignLabCubes.Result removedB = layer.RemoveAt(2, 1, 1, 4);
        DesignLabCubes.Result emptyCell = layer.RemoveAt(2, 1, 1, 4);
        layer.Place(Cube, 1, 1, 1, 0, 0, out PlotCube? c);

        Assert.Multiple(() => {
            Assert.That(removedA, Is.True);
            Assert.That(again, Is.False);
            Assert.That(removedB, Is.EqualTo(DesignLabCubes.Result.Removed));
            Assert.That(emptyCell, Is.EqualTo(DesignLabCubes.Result.Empty));
            Assert.That(layer.HandleAt(2, 1, 1), Is.Null);
            Assert.That(c!.Id, Is.Not.EqualTo(a.Id), "a cube placed again at a cell gets a new handle");
            Assert.That(layer.Remove(a.Id, 4), Is.False);
            Assert.That(sent.Take(2).Select(Convert.ToHexString), Is.EqualTo(new[] {
                Hex(CubePacket.RemoveCube(4, new Vector3B(1, 1, 1))), Hex(CubePacket.RemoveCube(4, new Vector3B(2, 1, 1))),
            }));
            Assert.That(b, Is.Not.Null);
        });
    }

    [Test]
    public void Rotate_TurnsTheCubeAQuarter() {
        DesignLabCubes layer = Layer();
        layer.Place(Cube, 1, 1, 1, 0, 0, out PlotCube? cube);
        sent.Clear();

        DesignLabCubes.Result result = layer.Rotate(1, 1, 1, true, 3, out PlotCube? turned);
        DesignLabCubes.Result empty = layer.Rotate(2, 1, 1, true, 3, out _);

        Assert.Multiple(() => {
            Assert.That(result, Is.EqualTo(DesignLabCubes.Result.Rotated));
            Assert.That(turned, Is.SameAs(cube));
            Assert.That(cube!.Rotation, Is.Not.EqualTo(0));
            Assert.That(empty, Is.EqualTo(DesignLabCubes.Result.Empty));
            Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(CubePacket.RotateCube(3, cube)) }));
        });
    }

    // The corners of the volume are cells, one step past any of them is not.
    [TestCase(-49, -48, 0, true)]
    [TestCase(24, 25, 23, true)]
    [TestCase(-49, 25, 23, true)]
    [TestCase(-50, 0, 1, false)]
    [TestCase(25, 0, 1, false)]
    [TestCase(0, -49, 1, false)]
    [TestCase(0, 26, 1, false)]
    [TestCase(10, 10, -1, false)]
    [TestCase(10, 10, 24, false)]
    // Past the sbyte range a cell would wrap into the volume (261 is 5 as a byte): still refused.
    [TestCase(261, 0, 1, false)]
    [TestCase(0, 0, 266, false)]
    public void Bounds_TheVolumeOnly(int x, int y, int z, bool inside) {
        DesignLabCubes layer = Layer();

        DesignLabCubes.Result place = layer.Place(Cube, x, y, z, 0, 0, out _);
        DesignLabCubes.Result fill = layer.Fill(Cube, x, y, z, x, y, z, 0, out int placed);

        Assert.Multiple(() => {
            Assert.That(place, Is.EqualTo(inside ? DesignLabCubes.Result.Placed : DesignLabCubes.Result.OutOfBounds));
            Assert.That(fill, Is.EqualTo(inside ? DesignLabCubes.Result.Placed : DesignLabCubes.Result.OutOfBounds));
            Assert.That(placed, Is.Zero, "the cell already holds the place's cube, or is out");
            Assert.That(layer.Count, Is.EqualTo(inside ? 1 : 0));
            Assert.That(layer.RemoveAt(x, y, z, 0), Is.EqualTo(inside ? DesignLabCubes.Result.Removed : DesignLabCubes.Result.OutOfBounds));
        });
    }

    // The 5x5 floor the player starts on stays: no cube is put on or taken from it.
    [TestCase(-4, -4)]
    [TestCase(0, 0)]
    [TestCase(-2, 0)]
    public void StartFloor_Stays(int x, int y) {
        DesignLabCubes layer = Layer();

        Assert.Multiple(() => {
            Assert.That(layer.Place(Cube, x, y, 0, 0, 0, out _), Is.EqualTo(DesignLabCubes.Result.StartFloor));
            Assert.That(layer.Place(Cube, x, y, 1, 0, 0, out _), Is.EqualTo(DesignLabCubes.Result.Placed), "the cell above is free");
            Assert.That(layer.Place(Cube, 1, y, 0, 0, 0, out _), Is.EqualTo(DesignLabCubes.Result.Placed), "next to the floor is free");
        });
        layer.Fill(Cube, -6, -6, 0, 2, 2, 0, 0, out int placed);
        Assert.That(placed, Is.EqualTo(9 * 9 - 25 - 1), "a fill over the floor skips it and the cube already there");
        Assert.That(layer.HandleAt(x, y, 0), Is.Null);
    }

    [TestCase(Plain)]
    [TestCase(Portal)]
    [TestCase(Maid)]
    [TestCase(Constant.PortalEntryId)]
    [TestCase(99999999)]
    public void NotACube_IsRefused(int itemId) {
        DesignLabCubes layer = Layer();

        Assert.Multiple(() => {
            Assert.That(layer.Place(itemId, 1, 1, 1, 0, 0, out _), Is.EqualTo(DesignLabCubes.Result.NotCube));
            Assert.That(layer.Fill(itemId, 1, 1, 1, 3, 3, 3, 0, out int placed), Is.EqualTo(DesignLabCubes.Result.NotCube));
            Assert.That(placed, Is.Zero);
            Assert.That(layer.Count, Is.Zero);
            Assert.That(sent, Is.Empty);
        });
    }

    // A fill is one LoadCubes with every cube it put, the cells in either corner order.
    [Test]
    public void Fill_IsOneLoadCubes_SkipsTakenCells() {
        DesignLabCubes layer = Layer();
        layer.Place(Cube, 5, 5, 5, 0, 0, out PlotCube? kept);
        sent.Clear();

        DesignLabCubes.Result result = layer.Fill(OtherCube, 6, 6, 6, 5, 5, 5, 90, out int placed);

        Assert.Multiple(() => {
            Assert.That(result, Is.EqualTo(DesignLabCubes.Result.Placed));
            Assert.That(placed, Is.EqualTo(7));
            Assert.That(layer.Count, Is.EqualTo(8));
            Assert.That(layer.HandleAt(5, 5, 5), Is.EqualTo(kept!.Id), "the taken cell keeps its cube");
            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(TestGameSession.Op(sent[0]), Is.EqualTo(SendOp.LoadCubes));
            Assert.That(LoadCubesCount(sent[0]), Is.EqualTo(7));
        });
    }

    private static int LoadCubesCount(byte[] packet) {
        var reader = new ByteReader(packet, 0);
        reader.Read<SendOp>();
        Assert.That(reader.ReadByte(), Is.EqualTo(0)); // Load: adds, the field's other cubes stay
        reader.ReadBool();
        return reader.ReadInt();
    }

    // 4000 cubes at most: a fill stops at the cap, a place past it is refused, a removed cube frees a place.
    [Test]
    public void Cap_FourThousand() {
        DesignLabCubes layer = Layer();

        // 74 x 74 x 1 = 5476 cells at z 1: the fill stops at 4000.
        DesignLabCubes.Result fill = layer.Fill(Cube, -49, -48, 1, 24, 25, 1, 0, out int placed);
        DesignLabCubes.Result place = layer.Place(Cube, 0, 0, 5, 0, 0, out _);
        DesignLabCubes.Result more = layer.Fill(Cube, 0, 0, 5, 1, 1, 5, 0, out int morePlaced);
        layer.RemoveAt(-49, -48, 1, 0);
        DesignLabCubes.Result afterRemove = layer.Place(Cube, 0, 0, 5, 0, 0, out _);

        Assert.Multiple(() => {
            Assert.That(fill, Is.EqualTo(DesignLabCubes.Result.Cap));
            Assert.That(placed, Is.EqualTo(DesignLabCubes.Cap));
            Assert.That(place, Is.EqualTo(DesignLabCubes.Result.Cap));
            Assert.That(more, Is.EqualTo(DesignLabCubes.Result.Cap));
            Assert.That(morePlaced, Is.Zero);
            Assert.That(afterRemove, Is.EqualTo(DesignLabCubes.Result.Placed));
            Assert.That(layer.Count, Is.EqualTo(DesignLabCubes.Cap));
        });
    }

    // The 4000-cube fill as the room's script or /designlab fill runs it: the time on the server and the one packet.
    [Test]
    public void Fill_FourThousand_OnePacket_Measured() {
        DesignLabCubes layer = Layer();
        layer.Fill(Cube, 1, 1, 10, 2, 2, 10, 0, out _); // warm up the code path
        layer.Clear(0);
        sent.Clear();

        long start = Stopwatch.GetTimestamp();
        layer.Fill(Cube, -49, -48, 1, 24, 25, 23, 0, out int placed);
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        int fillPackets = sent.Count;
        int fillBytes = sent.Sum(packet => packet.Length);
        sent.Clear();
        start = Stopwatch.GetTimestamp();
        int cleared = layer.Clear(0);
        double clearMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        TestContext.Progress.WriteLine($"fill {placed} cubes: {ms:0.0} ms, {fillPackets} packet(s), {fillBytes} bytes; clear {cleared}: {clearMs:0.0} ms, "
                                       + $"{sent.Count} packets, {sent.Sum(packet => packet.Length)} bytes");

        Assert.Multiple(() => {
            Assert.That(placed, Is.EqualTo(DesignLabCubes.Cap));
            Assert.That(fillPackets, Is.EqualTo(1));
            Assert.That(cleared, Is.EqualTo(DesignLabCubes.Cap));
            Assert.That(sent, Has.Count.EqualTo(DesignLabCubes.Cap), "the client removes one cube per packet");
        });
    }

    // Play empties the layer (one remove each, for everyone in the room); the room closing empties it without packets
    // and it takes no cube after.
    [Test]
    public void Clear_ThenClose() {
        DesignLabCubes layer = Layer();
        layer.Fill(Cube, 1, 1, 1, 2, 2, 1, 0, out _);
        sent.Clear();

        int cleared = layer.Clear(9);
        List<byte[]> clearPackets = sent.ToList();
        layer.Place(Cube, 1, 1, 1, 0, 0, out PlotCube? kept);
        sent.Clear();
        layer.Close();

        Assert.Multiple(() => {
            Assert.That(cleared, Is.EqualTo(4));
            Assert.That(clearPackets.Select(TestGameSession.Op), Is.All.EqualTo(SendOp.ResponseCube));
            Assert.That(clearPackets, Has.Count.EqualTo(4));
            Assert.That(layer.Count, Is.Zero);
            Assert.That(layer.Remove(kept!.Id, 0), Is.False);
            Assert.That(sent, Is.Empty);
            Assert.That(layer.Place(Cube, 1, 1, 1, 0, 0, out _), Is.EqualTo(DesignLabCubes.Result.Closed));
            Assert.That(layer.Fill(Cube, 1, 1, 1, 2, 2, 1, 0, out int placed), Is.EqualTo(DesignLabCubes.Result.Closed));
            Assert.That(placed, Is.Zero);
            Assert.That(layer.Snapshot(), Is.Empty);
        });
    }
    #endregion

    #region field
    // The character stands in its own lab room (lab) or a plain field, with the cube items known.
    private static TestGameSession InField(bool lab) {
        var test = new TestGameSession();
        test.Register(Items.Values.ToArray());
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(lab ? DesignLabRules.MapId : 2000062));
        if (lab) {
            typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(session.Field,
                new InstanceFieldMetadata(DesignLabRules.MapId, InstanceType.GameMaker, 0, false, 0, false, 0, 0, 0, 0));
            session.Field!.SetDesignLabOwner(session.CharacterId);
        }
        test.TakeSent();
        return test;
    }

    private static CommandRouter Router(GameSession session) {
        var builder = new ContainerBuilder();
        builder.RegisterType<DesignLabCommand>().As<GameCommand>().InstancePerDependency();
        var router = new CommandRouter(session, builder.Build());
        router.RegisterCommands();
        return router;
    }

    // A field that is no lab room has no layer, and the commands build nothing.
    [Test]
    public void NoLayerOutsideALab() {
        TestGameSession test = InField(lab: false);
        test.Session.Field!.SetDesignLabOwner(0); // no owner: still no layer

        Router(test.Session).Invoke($"designlab cube {Cube} 1 1 1");

        Assert.Multiple(() => {
            Assert.That(test.Session.Field!.DesignLabCubes, Is.Null);
            Assert.That(test.TakeSent().Select(Convert.ToHexString),
                Is.EqualTo(new[] { Hex(NoticePacket.Message("Cubes are built in your own design lab.")) }));
        });
    }

    // Another character's lab: its commands build nothing there.
    [Test]
    public void Commands_OnlyInYourOwnLab() {
        TestGameSession test = InField(lab: true);
        test.Session.Field!.SetDesignLabOwner(test.Session.CharacterId + 1);

        Router(test.Session).Invoke($"designlab fill {Cube} 1 1 1 2 2 2");

        Assert.That(test.Session.Field.DesignLabCubes!.Count, Is.Zero);
    }

    [Test]
    public void Commands_CubeFillUncube() {
        TestGameSession test = InField(lab: true);
        CommandRouter router = Router(test.Session);
        DesignLabCubes layer = test.Session.Field!.DesignLabCubes!;

        router.Invoke($"designlab cube {Cube} 1 1 1 90");
        router.Invoke($"designlab fill {Cube} 3 3 3 4 4 4");
        int afterFill = layer.Count;
        router.Invoke("designlab uncube 1 1 1");
        int afterUncube = layer.Count;
        router.Invoke($"designlab cube {Cube} 30 1 1");
        router.Invoke("designlab uncube");

        Assert.Multiple(() => {
            Assert.That(afterFill, Is.EqualTo(9));
            Assert.That(afterUncube, Is.EqualTo(8));
            Assert.That(layer.Count, Is.Zero);
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(Hex(NoticePacket.Message(DesignLabCubes.Message(DesignLabCubes.Result.OutOfBounds)))));
        });
    }

    private static void Build(GameSession session, byte command, Vector3B cell, int itemId = 0, bool clockwise = true) {
        new RequestCubeHandler { TableMetadata = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.Write<Vector3B>(cell);
            if (command is 10 or 15) {
                writer.WriteClass<HeldCube>(new PlotCube(Items[itemId]) { Type = PlotCube.CubeType.Default });
                writer.WriteFloat(0);
            } else if (command == 14) {
                writer.WriteBool(clockwise);
            }
        }));
    }

    private static List<string> Sent(TestGameSession test) => test.TakeSent().Select(Convert.ToHexString).ToList();

    // The owner's build tool places, replaces, turns and removes on the layer, every change sent to the room.
    [Test]
    public void BuildTool_PlaceReplaceRotateRemove() {
        TestGameSession test = InField(lab: true);
        GameSession session = test.Session;
        DesignLabCubes layer = session.Field!.DesignLabCubes!;
        int by = session.Player.ObjectId;
        var cell = new Vector3B(2, 3, 1);

        session.HeldCube = new PlotCube(Items[Cube]) { Type = PlotCube.CubeType.Default };
        Build(session, 10, cell, Cube);
        PlotCube placed = layer.Snapshot().Single();
        List<string> placeSent = Sent(test);
        session.HeldCube = new PlotCube(Items[OtherCube]) { Type = PlotCube.CubeType.Default };
        Build(session, 15, cell, OtherCube);
        PlotCube replaced = layer.Snapshot().Single();
        string replaceExpected = Hex(CubePacket.ReplaceCube(by, replaced));
        List<string> replaceSent = Sent(test);
        Build(session, 14, cell);
        List<string> rotateSent = Sent(test);
        Build(session, 12, cell);
        List<string> removeSent = Sent(test);
        Build(session, 12, cell);
        List<string> emptySent = Sent(test);

        Assert.Multiple(() => {
            Assert.That(placed.ItemId, Is.EqualTo(Cube));
            Assert.That(placeSent, Is.EqualTo(new[] { Hex(CubePacket.PlaceCube(by, placed)) }));
            Assert.That(replaced.ItemId, Is.EqualTo(OtherCube));
            Assert.That(replaceSent, Is.EqualTo(new[] { replaceExpected }));
            Assert.That(rotateSent, Is.EqualTo(new[] { Hex(CubePacket.RotateCube(by, replaced)) }));
            Assert.That(removeSent, Is.EqualTo(new[] { Hex(CubePacket.RemoveCube(by, cell)) }));
            Assert.That(emptySent, Is.EqualTo(new[] { Hex(CubePacket.EditError(CubePacket.Edit.Remove, UgcMapError.s_ugcmap_no_cube_to_remove, by)) }));
            Assert.That(layer.Count, Is.Zero);
        });
    }

    // The build tool's refusals in the client's own error texts: no held cube, another item than the one held, the
    // start floor, out of the volume, and a lab that is not the builder's.
    [Test]
    public void BuildTool_Refusals() {
        TestGameSession test = InField(lab: true);
        GameSession session = test.Session;
        DesignLabCubes layer = session.Field!.DesignLabCubes!;
        int by = session.Player.ObjectId;

        Build(session, 10, new Vector3B(1, 1, 1), Cube);
        List<string> noHeld = Sent(test);
        session.HeldCube = new PlotCube(Items[OtherCube]) { Type = PlotCube.CubeType.Default };
        Build(session, 10, new Vector3B(1, 1, 1), Cube);
        List<string> otherHeld = Sent(test);
        session.HeldCube = new PlotCube(Items[Cube]) { Type = PlotCube.CubeType.Default };
        Build(session, 10, new Vector3B(0, 0, 0), Cube);
        List<string> startFloor = Sent(test);
        Build(session, 10, new Vector3B(30, 0, 1), Cube);
        List<string> outside = Sent(test);
        session.Field.SetDesignLabOwner(session.CharacterId + 1);
        Build(session, 10, new Vector3B(1, 1, 1), Cube);
        List<string> notOwner = Sent(test);

        Assert.Multiple(() => {
            Assert.That(noHeld, Is.EqualTo(new[] { Hex(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_null_cube_item_info, by)) }));
            Assert.That(otherHeld, Is.EqualTo(noHeld));
            Assert.That(startFloor, Is.EqualTo(new[] { Hex(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_cant_create_on_place, by)) }));
            Assert.That(outside, Is.EqualTo(new[] { Hex(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_area_limit, by)) }));
            Assert.That(notOwner, Is.EqualTo(new[] { Hex(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_dont_have_ownership, by)) }));
            Assert.That(layer.Count, Is.Zero);
        });
    }

    // No item moves: a placed cube takes nothing from the bag or the furnishing storage, a removed one gives nothing
    // back, and no install/uninstall condition counts.
    [Test]
    public void BuildTool_NoItemFlow() {
        TestGameSession test = InField(lab: true);
        GameSession session = test.Session;
        long stored = session.Item.Furnishing.AddCube(Cube);
        Item before = session.Item.Furnishing.GetCube(stored)!;
        int amount = before.Amount;
        session.HeldCube = new PlotCube(Items[Cube]) { Type = PlotCube.CubeType.Default, Id = stored };
        test.TakeSent();

        Build(session, 10, new Vector3B(1, 1, 1), Cube);
        Build(session, 12, new Vector3B(1, 1, 1));
        List<SendOp> ops = test.TakeSentOps();

        Assert.Multiple(() => {
            Assert.That(session.Item.Furnishing.GetCube(stored)?.Amount, Is.EqualTo(amount));
            Assert.That(session.Item.Furnishing.GetItem(Cube)?.Amount, Is.EqualTo(amount));
            Assert.That(session.Item.Furnishing.GetPlacedCube(stored), Is.Null);
            Assert.That(ops, Does.Not.Contain(SendOp.FurnishingInventory));
            Assert.That(ops, Does.Not.Contain(SendOp.FurnishingStorage));
            Assert.That(ops, Does.Not.Contain(SendOp.ItemInventory));
            Assert.That(ops, Is.EqualTo(new[] { SendOp.ResponseCube, SendOp.ResponseCube }));
        });
    }

    // A player who enters the room (its LoadUgcMap) gets the whole layer in its LoadCubes.
    [Test]
    public void Entering_GetsTheLayer() {
        TestGameSession test = InField(lab: true);
        DesignLabCubes layer = test.Session.Field!.DesignLabCubes!;
        layer.Fill(Cube, 1, 1, 1, 3, 3, 1, 0, out _);
        layer.Place(OtherCube, 10, 10, 10, 0, 0, out PlotCube? single);
        test.TakeSent();

        new LoadUgcMapHandler { GameStorage = test.Session.GameStorage }.Handle(test.Session,
            TestGameSession.Packet(writer => writer.WriteInt(GameSession.FIELD_KEY)));
        byte[] load = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.LoadCubes && packet[2] == 0);

        Assert.That(load, Is.EqualTo(LoadCubesPacket.Load(layer.Snapshot()).ToArray()));
        Assert.That(LoadCubesCount(load), Is.EqualTo(10));
        Assert.That(single, Is.Not.Null);
    }

    // The room closing (its field disposed) empties the layer and takes no cube after.
    [Test]
    public void RoomClose_EmptiesTheLayer() {
        TestGameSession test = InField(lab: true);
        FieldManager field = test.Session.Field!;
        DesignLabCubes layer = field.DesignLabCubes!;
        layer.Fill(Cube, 1, 1, 1, 3, 3, 1, 0, out _);
        var thread = new Thread(() => { });
        thread.Start();
        thread.Join();
        typeof(FieldManager).GetField("thread", Any)!.SetValue(field, thread);
        typeof(FieldManager).GetField("cancel", Any)!.SetValue(field, new CancellationTokenSource());
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(field, RuntimeHelpers.GetUninitializedObject(typeof(Navigation)));
        typeof(FieldManager).GetField("<DebugGraphicsContext>k__BackingField", Any)!.SetValue(field, new HeadlessGraphicsContext());

        field.Dispose();

        Assert.Multiple(() => {
            Assert.That(field.Disposed, Is.True);
            Assert.That(layer.Count, Is.Zero);
            Assert.That(layer.Place(Cube, 1, 1, 1, 0, 0, out _), Is.EqualTo(DesignLabCubes.Result.Closed));
        });
    }
    #endregion
}
