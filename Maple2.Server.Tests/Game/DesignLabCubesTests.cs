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
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game;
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
// the /designlab cube commands) and by its owner's build tool; cells x -24..0, y -24..0, z 0..23 without the start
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

        DesignLabCubes.Result result = layer.Place(Cube, -7, -17, 2, 90, 15, out PlotCube? cube);

        Assert.Multiple(() => {
            Assert.That(result, Is.EqualTo(DesignLabCubes.Result.Placed));
            Assert.That(cube!.ItemId, Is.EqualTo(Cube));
            Assert.That(cube.Position, Is.EqualTo(new Vector3B(-7, -17, 2)));
            Assert.That(cube.Rotation, Is.EqualTo(90));
            Assert.That(layer.HandleAt(-7, -17, 2), Is.EqualTo(cube.Id));
            Assert.That(layer.Count, Is.EqualTo(1));
            Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(CubePacket.PlaceCube(15, cube)) }));
        });
    }

    [Test]
    public void Place_OnATakenCell_IsRefused_ReplaceSwapsIt() {
        DesignLabCubes layer = Layer();
        layer.Place(Cube, -9, -9, 1, 0, 0, out PlotCube? first);
        sent.Clear();

        DesignLabCubes.Result taken = layer.Place(OtherCube, -9, -9, 1, 0, 0, out PlotCube? none);
        List<byte[]> afterTaken = sent.ToList();
        DesignLabCubes.Result replaced = layer.Place(OtherCube, -9, -9, 1, 0, 0, out PlotCube? second, replace: true);

        Assert.Multiple(() => {
            Assert.That(taken, Is.EqualTo(DesignLabCubes.Result.Taken));
            Assert.That(none, Is.Null);
            Assert.That(afterTaken, Is.Empty);
            Assert.That(replaced, Is.EqualTo(DesignLabCubes.Result.Replaced));
            Assert.That(second!.ItemId, Is.EqualTo(OtherCube));
            Assert.That(second.Id, Is.Not.EqualTo(first!.Id));
            Assert.That(layer.HandleAt(-9, -9, 1), Is.EqualTo(second.Id));
            Assert.That(layer.Remove(first.Id, 0), Is.False, "the replaced cube's handle is dead");
            Assert.That(layer.Count, Is.EqualTo(1));
            Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(CubePacket.ReplaceCube(0, second)) }));
        });
    }

    [Test]
    public void Replace_OfAnEmptyCell_IsRefused() {
        DesignLabCubes layer = Layer();

        Assert.That(layer.Place(Cube, -9, -9, 1, 0, 0, out _, replace: true), Is.EqualTo(DesignLabCubes.Result.Empty));
        Assert.That(layer.Count, Is.Zero);
        Assert.That(sent, Is.Empty);
    }

    [Test]
    public void Remove_ByHandleAndByCell_AHandleDiesWithItsCube() {
        DesignLabCubes layer = Layer();
        layer.Place(Cube, -9, -9, 1, 0, 0, out PlotCube? a);
        layer.Place(Cube, -8, -9, 1, 0, 0, out PlotCube? b);
        sent.Clear();

        bool removedA = layer.Remove(a!.Id, 4);
        bool again = layer.Remove(a.Id, 4);
        DesignLabCubes.Result removedB = layer.RemoveAt(-8, -9, 1, 4);
        DesignLabCubes.Result emptyCell = layer.RemoveAt(-8, -9, 1, 4);
        layer.Place(Cube, -9, -9, 1, 0, 0, out PlotCube? c);

        Assert.Multiple(() => {
            Assert.That(removedA, Is.True);
            Assert.That(again, Is.False);
            Assert.That(removedB, Is.EqualTo(DesignLabCubes.Result.Removed));
            Assert.That(emptyCell, Is.EqualTo(DesignLabCubes.Result.Empty));
            Assert.That(layer.HandleAt(-8, -9, 1), Is.Null);
            Assert.That(c!.Id, Is.Not.EqualTo(a.Id), "a cube placed again at a cell gets a new handle");
            Assert.That(layer.Remove(a.Id, 4), Is.False);
            Assert.That(sent.Take(2).Select(Convert.ToHexString), Is.EqualTo(new[] {
                Hex(CubePacket.RemoveCube(4, new Vector3B(-9, -9, 1))), Hex(CubePacket.RemoveCube(4, new Vector3B(-8, -9, 1))),
            }));
            Assert.That(b, Is.Not.Null);
        });
    }

    [Test]
    public void Rotate_TurnsTheCubeAQuarter() {
        DesignLabCubes layer = Layer();
        layer.Place(Cube, -9, -9, 1, 0, 0, out PlotCube? cube);
        sent.Clear();

        DesignLabCubes.Result result = layer.Rotate(-9, -9, 1, true, 3, out PlotCube? turned);
        DesignLabCubes.Result empty = layer.Rotate(-8, -9, 1, true, 3, out _);

        Assert.Multiple(() => {
            Assert.That(result, Is.EqualTo(DesignLabCubes.Result.Rotated));
            Assert.That(turned, Is.SameAs(cube));
            Assert.That(cube!.Rotation, Is.Not.EqualTo(0));
            Assert.That(empty, Is.EqualTo(DesignLabCubes.Result.Empty));
            Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(CubePacket.RotateCube(3, cube)) }));
        });
    }

    // The corners of the volume are cells, one step past any of them is not.
    [TestCase(-24, -24, 0, true)]
    [TestCase(0, 0, 23, true)]
    [TestCase(-24, 0, 23, true)]
    [TestCase(0, -24, 1, true)]
    [TestCase(-25, 0, 1, false)]
    // x 1 and y 1 are the map's walls, z 24 its ceiling.
    [TestCase(1, 0, 1, false)]
    [TestCase(1, -10, 0, false)]
    [TestCase(0, -25, 1, false)]
    [TestCase(0, 1, 1, false)]
    [TestCase(-10, 1, 5, false)]
    [TestCase(-10, -10, -1, false)]
    [TestCase(-10, -10, 24, false)]
    // Past the sbyte range a cell would wrap into the volume (232 is -24 as an sbyte, 266 is 10): still refused.
    [TestCase(232, 0, 1, false)]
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
            Assert.That(layer.Place(Cube, -5, y, 0, 0, 0, out _), Is.EqualTo(DesignLabCubes.Result.Placed), "next to the floor is free");
        });
        layer.Fill(Cube, -8, -8, 0, 0, 0, 0, 0, out int placed);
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
            Assert.That(layer.Place(itemId, -9, -9, 1, 0, 0, out _), Is.EqualTo(DesignLabCubes.Result.NotCube));
            Assert.That(layer.Fill(itemId, -9, -9, 1, -7, -7, 3, 0, out int placed), Is.EqualTo(DesignLabCubes.Result.NotCube));
            Assert.That(placed, Is.Zero);
            Assert.That(layer.Count, Is.Zero);
            Assert.That(sent, Is.Empty);
        });
    }

    // A fill is one LoadCubes with every cube it put, the cells in either corner order.
    [Test]
    public void Fill_IsOneLoadCubes_SkipsTakenCells() {
        DesignLabCubes layer = Layer();
        layer.Place(Cube, -5, -5, 5, 0, 0, out PlotCube? kept);
        sent.Clear();

        DesignLabCubes.Result result = layer.Fill(OtherCube, -4, -4, 6, -5, -5, 5, 90, out int placed);

        Assert.Multiple(() => {
            Assert.That(result, Is.EqualTo(DesignLabCubes.Result.Placed));
            Assert.That(placed, Is.EqualTo(7));
            Assert.That(layer.Count, Is.EqualTo(8));
            Assert.That(layer.HandleAt(-5, -5, 5), Is.EqualTo(kept!.Id), "the taken cell keeps its cube");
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

    // 4000 cubes at most: a fill that would pass the cap places nothing, a place past it is refused, a removed cube
    // frees a place.
    [Test]
    public void Cap_FourThousand() {
        DesignLabCubes layer = Layer();

        // 25 x 25 x 8 = 5000 cells at z 1-8: more than the cap, so nothing.
        DesignLabCubes.Result over = layer.Fill(Cube, -24, -24, 1, 0, 0, 8, 0, out int overPlaced);
        int overSent = sent.Count;
        // 20 x 20 x 10 = 4000 exactly.
        DesignLabCubes.Result fill = layer.Fill(Cube, -24, -24, 0, -5, -5, 9, 0, out int placed);
        DesignLabCubes.Result place = layer.Place(Cube, 0, 0, 5, 0, 0, out _);
        DesignLabCubes.Result more = layer.Fill(Cube, -1, -1, 5, 0, 0, 5, 0, out int morePlaced);
        layer.RemoveAt(-5, -5, 0, 0);
        DesignLabCubes.Result afterRemove = layer.Place(Cube, 0, 0, 5, 0, 0, out _);

        Assert.Multiple(() => {
            Assert.That(over, Is.EqualTo(DesignLabCubes.Result.Cap));
            Assert.That(overPlaced, Is.Zero);
            Assert.That(overSent, Is.Zero);
            Assert.That(fill, Is.EqualTo(DesignLabCubes.Result.Placed));
            Assert.That(placed, Is.EqualTo(DesignLabCubes.Cap));
            Assert.That(place, Is.EqualTo(DesignLabCubes.Result.Cap));
            Assert.That(more, Is.EqualTo(DesignLabCubes.Result.Cap));
            Assert.That(morePlaced, Is.Zero);
            Assert.That(afterRemove, Is.EqualTo(DesignLabCubes.Result.Placed));
            Assert.That(layer.Count, Is.EqualTo(DesignLabCubes.Cap));
        });
    }

    // Near the cap a fill whose free cells would pass it places none of them; one that fits (taken cells and the start
    // floor not counted) places them all.
    [Test]
    public void Fill_AtTheCap_AllOrNothing() {
        DesignLabCubes layer = Layer();
        layer.Fill(Cube, -24, -24, 0, -5, -5, 8, 0, out _); // 3600
        layer.Fill(Cube, -24, -24, 9, -5, -6, 9, 0, out _); // 380: 3980 in the room
        sent.Clear();

        DesignLabCubes.Result over = layer.Fill(Cube, -24, -24, 10, -18, -22, 10, 0, out int overPlaced); // 21 free cells
        int overSent = sent.Count;
        DesignLabCubes.Result fits = layer.Fill(Cube, -4, -7, 0, 0, 0, 0, 0, out int fitPlaced); // 40 cells, 25 of them floor: 15
        DesignLabCubes.Result taken = layer.Fill(Cube, -9, -6, 9, -5, -5, 9, 0, out int takenPlaced); // 10 cells, 5 taken: to 4000

        Assert.Multiple(() => {
            Assert.That(over, Is.EqualTo(DesignLabCubes.Result.Cap));
            Assert.That(overPlaced, Is.Zero);
            Assert.That(overSent, Is.Zero);
            Assert.That(fits, Is.EqualTo(DesignLabCubes.Result.Placed));
            Assert.That(fitPlaced, Is.EqualTo(15));
            Assert.That(taken, Is.EqualTo(DesignLabCubes.Result.Placed));
            Assert.That(takenPlaced, Is.EqualTo(5));
            Assert.That(layer.Count, Is.EqualTo(DesignLabCubes.Cap));
        });
    }

    // A rotation is 0, 90, 180 or 270: others are refused, a whole turn either way wraps.
    [TestCase(45f, null)]
    [TestCase(float.NaN, null)]
    [TestCase(float.PositiveInfinity, null)]
    [TestCase(90.5f, null)]
    [TestCase(-90f, 270f)]
    [TestCase(360f, 0f)]
    [TestCase(-720f, 0f)]
    [TestCase(450f, 90f)]
    [TestCase(180f, 180f)]
    public void Rotation_QuarterTurnsOnly(float rotation, float? stored) {
        DesignLabCubes layer = Layer();

        DesignLabCubes.Result place = layer.Place(Cube, -9, -9, 1, rotation, 0, out PlotCube? cube);
        DesignLabCubes.Result fill = layer.Fill(Cube, -7, -7, 1, -6, -6, 1, rotation, out int placed);

        Assert.Multiple(() => {
            Assert.That(DesignLabCubes.CubeRotation(rotation), Is.EqualTo(stored));
            if (stored is null) {
                Assert.That(place, Is.EqualTo(DesignLabCubes.Result.BadRotation));
                Assert.That(fill, Is.EqualTo(DesignLabCubes.Result.BadRotation));
                Assert.That(placed, Is.Zero);
                Assert.That(layer.Count, Is.Zero);
                Assert.That(sent, Is.Empty);
            } else {
                Assert.That(place, Is.EqualTo(DesignLabCubes.Result.Placed));
                Assert.That(cube!.Rotation, Is.EqualTo(stored));
                Assert.That(fill, Is.EqualTo(DesignLabCubes.Result.Placed));
                Assert.That(layer.Snapshot().Select(c => c.Rotation), Is.All.EqualTo(stored));
            }
        });
    }

    // Who placed a cube: Clear(scriptOnly) takes the script's cubes and leaves the hand-built ones; a replace takes the
    // new cube's origin; Clear() takes all.
    [Test]
    public void Clear_ScriptOnly_KeepsHandBuiltCubes() {
        DesignLabCubes layer = Layer();
        layer.Place(Cube, -9, -9, 1, 0, 0, out PlotCube? hand);
        layer.Fill(Cube, -7, -7, 1, -6, -6, 1, 0, out _, DesignLabCubes.Origin.Script);
        layer.Place(Cube, -4, -4, 1, 0, 0, out _, origin: DesignLabCubes.Origin.Script);
        layer.Place(OtherCube, -4, -4, 1, 0, 0, out PlotCube? handOverScript, replace: true);
        layer.Place(OtherCube, -9, -9, 2, 0, 0, out _);
        layer.Place(Cube, -9, -9, 2, 0, 0, out _, replace: true, origin: DesignLabCubes.Origin.Script);
        sent.Clear();

        int scriptCleared = layer.Clear(0, scriptOnly: true);
        int scriptSent = sent.Count;
        List<long?> left = [layer.HandleAt(-9, -9, 1), layer.HandleAt(-4, -4, 1)];
        int again = layer.Clear(0, scriptOnly: true);
        int all = layer.Clear(0);

        Assert.Multiple(() => {
            Assert.That(scriptCleared, Is.EqualTo(5), "the fill's 4 and the script's replace");
            Assert.That(scriptSent, Is.EqualTo(5));
            Assert.That(left, Is.EqualTo(new long?[] { hand!.Id, handOverScript!.Id }));
            Assert.That(again, Is.Zero);
            Assert.That(all, Is.EqualTo(2));
            Assert.That(layer.Count, Is.Zero);
        });
    }

    // A script's remove (scriptOnly) by handle or by cell leaves a cube placed by hand (a hand replace over a script cube
    // included) and sends nothing; it takes a script cube. Without scriptOnly (the owner's console) the hand cube goes.
    [Test]
    public void Remove_ScriptOnly_LeavesHandBuiltCubes() {
        DesignLabCubes layer = Layer();
        layer.Place(Cube, -9, -9, 1, 0, 0, out PlotCube? hand);
        layer.Place(Cube, -8, -9, 1, 0, 0, out _, origin: DesignLabCubes.Origin.Script);
        layer.Place(OtherCube, -8, -9, 1, 0, 0, out PlotCube? handOverScript, replace: true);
        layer.Place(Cube, -7, -9, 1, 0, 0, out PlotCube? script1, origin: DesignLabCubes.Origin.Script);
        layer.Place(Cube, -6, -9, 1, 0, 0, out _, origin: DesignLabCubes.Origin.Script);
        sent.Clear();

        bool byHandle = layer.Remove(hand!.Id, 0, scriptOnly: true);
        DesignLabCubes.Result byCell = layer.RemoveAt(-9, -9, 1, 0, scriptOnly: true);
        DesignLabCubes.Result overScript = layer.RemoveAt(-8, -9, 1, 0, scriptOnly: true);
        int refusedSent = sent.Count;
        List<long?> left = [layer.HandleAt(-9, -9, 1), layer.HandleAt(-8, -9, 1)];
        bool scriptByHandle = layer.Remove(script1!.Id, 0, scriptOnly: true);
        DesignLabCubes.Result scriptByCell = layer.RemoveAt(-6, -9, 1, 0, scriptOnly: true);
        int scriptSent = sent.Count - refusedSent;
        bool owner = layer.Remove(hand.Id, 0);

        Assert.Multiple(() => {
            Assert.That(byHandle, Is.False);
            Assert.That(byCell, Is.EqualTo(DesignLabCubes.Result.HandCube));
            Assert.That(overScript, Is.EqualTo(DesignLabCubes.Result.HandCube));
            Assert.That(refusedSent, Is.Zero);
            Assert.That(left, Is.EqualTo(new long?[] { hand.Id, handOverScript!.Id }));
            Assert.That(scriptByHandle, Is.True);
            Assert.That(scriptByCell, Is.EqualTo(DesignLabCubes.Result.Removed));
            Assert.That(scriptSent, Is.EqualTo(2));
            Assert.That(owner, Is.True);
            Assert.That(layer.Count, Is.EqualTo(1));
            Assert.That(DesignLabCubes.Message(DesignLabCubes.Result.HandCube), Is.Not.Empty);
        });
    }

    // The start floor cannot be removed or turned (it is not the layer's) and says so.
    [Test]
    public void StartFloor_RemoveAndRotate_AreRefused() {
        DesignLabCubes layer = Layer();

        Assert.Multiple(() => {
            Assert.That(layer.RemoveAt(-2, -2, 0, 0), Is.EqualTo(DesignLabCubes.Result.StartFloor));
            Assert.That(layer.Rotate(-2, -2, 0, true, 0, out _), Is.EqualTo(DesignLabCubes.Result.StartFloor));
            Assert.That(layer.RemoveAt(-2, -2, 1, 0), Is.EqualTo(DesignLabCubes.Result.Empty), "above the floor is the layer's");
            Assert.That(sent, Is.Empty);
        });
    }

    // The 4000-cube fill as the room's script or /designlab fill runs it: the time on the server and the one packet.
    [Test]
    public void Fill_FourThousand_OnePacket_Measured() {
        DesignLabCubes layer = Layer();
        layer.Fill(Cube, -9, -9, 10, -8, -8, 10, 0, out _); // warm up the code path
        layer.Clear(0);
        sent.Clear();

        long start = Stopwatch.GetTimestamp();
        layer.Fill(Cube, -24, -24, 0, -5, -5, 9, 0, out int placed);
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
        layer.Fill(Cube, -9, -9, 1, -8, -8, 1, 0, out _);
        sent.Clear();

        int cleared = layer.Clear(9);
        List<byte[]> clearPackets = sent.ToList();
        layer.Place(Cube, -9, -9, 1, 0, 0, out PlotCube? kept);
        sent.Clear();
        layer.Close();

        Assert.Multiple(() => {
            Assert.That(cleared, Is.EqualTo(4));
            Assert.That(clearPackets.Select(TestGameSession.Op), Is.All.EqualTo(SendOp.ResponseCube));
            Assert.That(clearPackets, Has.Count.EqualTo(4));
            Assert.That(layer.Count, Is.Zero);
            Assert.That(layer.Remove(kept!.Id, 0), Is.False);
            Assert.That(sent, Is.Empty);
            Assert.That(layer.Place(Cube, -9, -9, 1, 0, 0, out _), Is.EqualTo(DesignLabCubes.Result.Closed));
            Assert.That(layer.Fill(Cube, -9, -9, 1, -8, -8, 1, 0, out int placed), Is.EqualTo(DesignLabCubes.Result.Closed));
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

        Router(test.Session).Invoke($"designlab cube {Cube} -9 -9 1");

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

        Router(test.Session).Invoke($"designlab fill {Cube} -9 -9 1 -8 -8 2");

        Assert.That(test.Session.Field.DesignLabCubes!.Count, Is.Zero);
    }

    [Test]
    public void Commands_CubeFillUncube() {
        TestGameSession test = InField(lab: true);
        CommandRouter router = Router(test.Session);
        DesignLabCubes layer = test.Session.Field!.DesignLabCubes!;

        router.Invoke($"designlab cube {Cube} -9 -9 1 90");
        router.Invoke($"designlab fill {Cube} -7 -7 3 -6 -6 4");
        int afterFill = layer.Count;
        router.Invoke("designlab uncube -9 -9 1");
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

    // The commands' refusals: a rotation that is not a quarter turn, the start floor, a fill past the cap (nothing placed).
    [Test]
    public void Commands_Refusals() {
        TestGameSession test = InField(lab: true);
        CommandRouter router = Router(test.Session);
        DesignLabCubes layer = test.Session.Field!.DesignLabCubes!;
        test.TakeSent();

        router.Invoke($"designlab cube {Cube} -9 -9 1 45");
        List<string> rotation = Sent(test);
        router.Invoke($"designlab fill {Cube} -9 -9 1 -8 -8 2 45");
        List<string> fillRotation = Sent(test);
        router.Invoke("designlab uncube -2 -2 0");
        List<string> floor = Sent(test);
        router.Invoke($"designlab fill {Cube} -24 -24 1 0 0 8");
        List<string> cap = Sent(test);

        Assert.Multiple(() => {
            Assert.That(DesignLabCubes.Message(DesignLabCubes.Result.BadRotation), Is.EqualTo("Rotation is 0, 90, 180 or 270."));
            Assert.That(rotation, Is.EqualTo(new[] { Hex(NoticePacket.Message(DesignLabCubes.Message(DesignLabCubes.Result.BadRotation))) }));
            Assert.That(fillRotation, Is.EqualTo(rotation));
            Assert.That(floor, Is.EqualTo(new[] { Hex(NoticePacket.Message(DesignLabCubes.Message(DesignLabCubes.Result.StartFloor))) }));
            Assert.That(cap, Is.EqualTo(new[] { Hex(NoticePacket.Message(DesignLabCubes.Message(DesignLabCubes.Result.Cap))) }));
            Assert.That(layer.Count, Is.Zero);
        });
    }

    private static void Build(GameSession session, byte command, Vector3B cell, int itemId = 0, bool clockwise = true, float rotation = 0) {
        new RequestCubeHandler { TableMetadata = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.Write<Vector3B>(cell);
            if (command is 10 or 15) {
                writer.WriteClass<HeldCube>(new PlotCube(Items[itemId]) { Type = PlotCube.CubeType.Default });
                writer.WriteFloat(rotation);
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
        var cell = new Vector3B(-8, -7, 1);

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
    // start floor (a cube on it, its removal, its turn), out of the volume, a rotation that is not a quarter turn, and a
    // lab that is not the builder's.
    [Test]
    public void BuildTool_Refusals() {
        TestGameSession test = InField(lab: true);
        GameSession session = test.Session;
        DesignLabCubes layer = session.Field!.DesignLabCubes!;
        int by = session.Player.ObjectId;

        Build(session, 10, new Vector3B(-9, -9, 1), Cube);
        List<string> noHeld = Sent(test);
        session.HeldCube = new PlotCube(Items[OtherCube]) { Type = PlotCube.CubeType.Default };
        Build(session, 10, new Vector3B(-9, -9, 1), Cube);
        List<string> otherHeld = Sent(test);
        session.HeldCube = new PlotCube(Items[Cube]) { Type = PlotCube.CubeType.Default };
        Build(session, 10, new Vector3B(0, 0, 0), Cube);
        List<string> startFloor = Sent(test);
        Build(session, 10, new Vector3B(30, 0, 1), Cube);
        List<string> outside = Sent(test);
        Build(session, 10, new Vector3B(-9, -9, 1), Cube, rotation: 45);
        List<string> badRotation = Sent(test);
        Build(session, 12, new Vector3B(-2, -2, 0));
        List<string> removeFloor = Sent(test);
        Build(session, 14, new Vector3B(-2, -2, 0));
        List<string> rotateFloor = Sent(test);
        session.Field.SetDesignLabOwner(session.CharacterId + 1);
        Build(session, 10, new Vector3B(-9, -9, 1), Cube);
        List<string> notOwner = Sent(test);

        Assert.Multiple(() => {
            Assert.That(noHeld, Is.EqualTo(new[] { Hex(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_null_cube_item_info, by)) }));
            Assert.That(otherHeld, Is.EqualTo(noHeld));
            Assert.That(startFloor, Is.EqualTo(new[] { Hex(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_cant_create_on_place, by)) }));
            Assert.That(outside, Is.EqualTo(new[] { Hex(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_area_limit, by)) }));
            Assert.That(badRotation, Is.EqualTo(new[] { Hex(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_cant_be_created, by)) }));
            Assert.That(removeFloor, Is.EqualTo(new[] { Hex(CubePacket.EditError(CubePacket.Edit.Remove, UgcMapError.s_ugcmap_cant_remove_default_cube, by)) }));
            Assert.That(rotateFloor, Is.EqualTo(new[] { Hex(CubePacket.EditError(CubePacket.Edit.Rotate, UgcMapError.s_ugcmap_cant_rotate_default_cube, by)) }));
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

        Build(session, 10, new Vector3B(-9, -9, 1), Cube);
        Build(session, 12, new Vector3B(-9, -9, 1));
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

    // A player who enters the room (its LoadUgcMap) gets the whole layer as a second LoadCubes (a load adds) after the
    // field's plot cubes, and the count of both in LoadUgcMap.
    [Test]
    public void Entering_GetsTheLayer() {
        TestGameSession test = InField(lab: true);
        DesignLabCubes layer = test.Session.Field!.DesignLabCubes!;
        layer.Fill(Cube, -9, -9, 1, -7, -7, 1, 0, out _);
        layer.Place(OtherCube, 0, 0, 10, 0, 0, out PlotCube? single);
        test.TakeSent();

        new LoadUgcMapHandler { GameStorage = test.Session.GameStorage }.Handle(test.Session,
            TestGameSession.Packet(writer => writer.WriteInt(GameSession.FIELD_KEY)));
        List<byte[]> all = test.TakeSent();
        List<byte[]> loads = all.Where(packet => TestGameSession.Op(packet) == SendOp.LoadCubes && packet[2] == 0).ToList();

        Assert.Multiple(() => {
            Assert.That(loads, Has.Count.EqualTo(2));
            Assert.That(LoadCubesCount(loads[0]), Is.Zero, "the field's plots have no cubes");
            Assert.That(loads[1], Is.EqualTo(LoadCubesPacket.Load(layer.Snapshot()).ToArray()));
            Assert.That(LoadCubesCount(loads[1]), Is.EqualTo(10));
            Assert.That(all.Select(Convert.ToHexString), Does.Contain(Hex(LoadUgcMapPacket.Load(10))));
            Assert.That(single, Is.Not.Null);
        });
    }

    // The owner's client gets the lab map as a massive construction field for its channel and account, as an update
    // (a later entry replaces it); a visitor gets none. A table event still writes channel 0 and no account.
    [Test]
    public void Entering_OwnRoom_SendsTheConstructionEvent() {
        TestGameSession test = InField(lab: true);
        GameSession session = test.Session;
        List<byte[]> owner = Load(test).Where(packet => TestGameSession.Op(packet) == SendOp.GameEvent).ToList();
        session.Field!.SetDesignLabOwner(session.CharacterId + 1);
        List<byte[]> visitor = Load(test).Where(packet => TestGameSession.Op(packet) == SendOp.GameEvent).ToList();
        string tableEvent = Convert.ToHexString(GameEventPacket.Add(new GameEvent(DesignLabRules.ConstructionEvent(0, 0).Metadata with {
            Data = new MassiveConstructionEvent([2000001]),
        })).ToArray());
        // The test server's channel is 0: a set channel and account show the writer sends both.
        string otherChannel = Convert.ToHexString(GameEventPacket.Reload(DesignLabRules.ConstructionEvent(7, 42)).ToArray());

        Assert.Multiple(() => {
            Assert.That(owner, Has.Count.EqualTo(1));
            Assert.That(owner[0][2], Is.EqualTo(3), "an update");
            Assert.That(Convert.ToHexString(owner[0]), Does.EndWith(Convert.ToHexString(BitConverter.GetBytes(DesignLabRules.ConstructionEventId))
                + "01000000" + Convert.ToHexString(BitConverter.GetBytes(DesignLabRules.MapId))
                + Convert.ToHexString(BitConverter.GetBytes((int) GameServer.GetChannel()))
                + "01000000" + Convert.ToHexString(BitConverter.GetBytes(session.AccountId))));
            Assert.That(visitor, Is.Empty);
            Assert.That(otherChannel, Does.EndWith(Convert.ToHexString(BitConverter.GetBytes(DesignLabRules.MapId)) + "07000000" + "01000000"
                + "2A00000000000000"));
            Assert.That(tableEvent, Does.EndWith("01000000" + Convert.ToHexString(BitConverter.GetBytes(2000001)) + "00000000" + "00000000"));
        });
    }

    // The owner's build tool starts in its room (the guide, the mode, the cube held); a visitor's does not.
    [Test]
    public void BuildMode_StartsInTheOwnersRoomOnly() {
        TestGameSession test = InField(lab: true);
        GameSession session = test.Session;
        string start = "01" + "01" + Convert.ToHexString(BitConverter.GetBytes(Cube)) + "0000000000000000" + "0000000000000000" + "00";
        var handler = new SetCraftModeHandler();
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteBytes(Convert.FromHexString(start))));
        List<SendOp> ownerSent = test.TakeSent().Select(TestGameSession.Op).ToList();
        int? held = session.HeldCube?.ItemId;
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteBytes(Convert.FromHexString("0000"))));
        test.TakeSent();

        session.Field!.SetDesignLabOwner(session.CharacterId + 1);
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteBytes(Convert.FromHexString(start))));

        Assert.Multiple(() => {
            Assert.That(ownerSent, Is.EqualTo(new[] { SendOp.GuideObject, SendOp.SetCraftMode }));
            Assert.That(held, Is.EqualTo(Cube));
            Assert.That(test.TakeSent(), Is.Empty);
            Assert.That(session.HeldCube, Is.Null);
            Assert.That(session.GuideObject, Is.Null);
        });
    }

    private static List<byte[]> Load(TestGameSession test) {
        new LoadUgcMapHandler { GameStorage = test.Session.GameStorage }.Handle(test.Session,
            TestGameSession.Packet(writer => writer.WriteInt(GameSession.FIELD_KEY)));
        return test.TakeSent();
    }

    // The room closing (its field disposed) empties the layer and takes no cube after.
    [Test]
    public void RoomClose_EmptiesTheLayer() {
        TestGameSession test = InField(lab: true);
        FieldManager field = test.Session.Field!;
        DesignLabCubes layer = field.DesignLabCubes!;
        layer.Fill(Cube, -9, -9, 1, -7, -7, 1, 0, out _);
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
            Assert.That(layer.Place(Cube, -9, -9, 1, 0, 0, out _), Is.EqualTo(DesignLabCubes.Result.Closed));
        });
    }

    // A project's cubes in place of every cube: each cube a RemoveCube, then the project's in one LoadCubes as the
    // owner's (a script Clear keeps them); what the room would refuse is skipped and counted, at most the cap is put.
    [Test]
    public void Reset_PutsTheProjectAsTheOwners() {
        DesignLabCubes layer = Layer();
        layer.Place(Cube, -1, -1, 1, 0, 0, out _);
        layer.Place(Cube, -2, -1, 1, 0, 0, out _, origin: DesignLabCubes.Origin.Script);
        sent.Clear();
        UgdCube[] project = [
            new(OtherCube, -1, -1, 1, 2), new(Cube, -4, -4, 4, 0),
            new(Cube, -30, 0, 1, 0), new(Cube, -2, -2, 0, 0), new(Cube, -5, -5, 5, 4), new(Plain, -6, -6, 6, 0), new(Portal, -7, -7, 7, 0),
            new(Cube, -4, -4, 4, 1),
        ];

        int put = layer.Reset(project, 9, out int skipped);
        List<byte[]> resetSent = sent.ToList();
        layer.Clear(0, scriptOnly: true);

        Assert.Multiple(() => {
            Assert.That(put, Is.EqualTo(2));
            Assert.That(skipped, Is.EqualTo(6));
            Assert.That(layer.HandCubes().OrderBy(cube => cube.X), Is.EqualTo(new[] { new UgdCube(Cube, -4, -4, 4, 0), new UgdCube(OtherCube, -1, -1, 1, 2) }));
            Assert.That(layer.Count, Is.EqualTo(2), "a script Clear keeps them");
            Assert.That(resetSent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.ResponseCube, SendOp.ResponseCube, SendOp.LoadCubes }));
            Assert.That(resetSent.Take(2).Select(Convert.ToHexString), Is.EquivalentTo(new[] {
                Hex(CubePacket.RemoveCube(9, new Vector3B(-1, -1, 1))), Hex(CubePacket.RemoveCube(9, new Vector3B(-2, -1, 1))) }));
            Assert.That(LoadCubesCount(resetSent[2]), Is.EqualTo(2));
        });
    }

    [Test]
    public void Reset_AtTheCap_AndClosed() {
        DesignLabCubes layer = Layer();
        List<UgdCube> project = Enumerable.Range(0, DesignLabCubes.Cap + 5)
            .Select(i => new UgdCube(Cube, (sbyte) (i % 25 - 24), (sbyte) (i / 25 % 25 - 24), (sbyte) (i / 625 + 1), 0)).ToList();

        int put = layer.Reset(project, 0, out int skipped);
        layer.Close();
        int closed = layer.Reset(project, 0, out _);

        Assert.Multiple(() => {
            Assert.That(put, Is.EqualTo(DesignLabCubes.Cap));
            Assert.That(skipped, Is.EqualTo(5));
            Assert.That(closed, Is.EqualTo(-1));
        });
    }

    // HandCubes: the owner's cubes with their quarter turns, not the script's.
    [Test]
    public void HandCubes_OwnersOnly() {
        DesignLabCubes layer = Layer();
        layer.Place(Cube, -1, -1, 1, 90, 0, out _);
        layer.Place(OtherCube, -2, -1, 1, 180, 0, out _);
        layer.Place(Cube, -3, -1, 1, 270, 0, out _, origin: DesignLabCubes.Origin.Script);

        Assert.That(layer.HandCubes().OrderBy(cube => cube.X), Is.EqualTo(new[] { new UgdCube(OtherCube, -2, -1, 1, 2), new UgdCube(Cube, -1, -1, 1, 1) }));
    }

    // The build tool on a taken cell is refused (the cube there stays); its cubes are the owner's, a project keeps them.
    [Test]
    public void BuildTool_TakenCell_IsRefused_CubesAreTheOwners() {
        TestGameSession test = InField(lab: true);
        GameSession session = test.Session;
        DesignLabCubes layer = session.Field!.DesignLabCubes!;
        int by = session.Player.ObjectId;
        session.HeldCube = new PlotCube(Items[Cube]) { Type = PlotCube.CubeType.Default };
        Build(session, 10, new Vector3B(-1, -1, 1), Cube, rotation: 90);
        test.TakeSent();

        Build(session, 10, new Vector3B(-1, -1, 1), Cube);
        List<string> taken = Sent(test);

        Assert.Multiple(() => {
            Assert.That(taken, Is.EqualTo(new[] { Hex(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_create_on_non_empty_area, by)) }));
            Assert.That(layer.HandCubes(), Is.EqualTo(new[] { new UgdCube(Cube, -1, -1, 1, 1) }));
        });
    }
    #endregion
}
