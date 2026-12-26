using Maple2.Server.Game.Model;
using Maple2.Server.Game.Manager.Field;
using System.Numerics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Manager;

// Taking a placed cube off the plot gives it back to the owner's furnishing storage in one write: the cube leaves the
// plot and its row, the storage stack is one higher in memory and in the store, and a removal that cannot be stored
// leaves the cube placed with the stack as it was. A position with no cube answers an error and changes nothing.
public class RemoveCubeStorageTests {
    private const int CubeItemId = 50200002;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Plot plot = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        test.Register(TestGameSession.Metadata(CubeItemId));
        test.Start();
        session.Housing.InitNewHome("home", null);
        plot = test.EnterHome();
        session.Field!.Players.Clear();
        typeof(GameSession).GetField("<SeatRelease>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, new SeatReleaseEcho());
        test.TakeSent();
    }

    // A placed cube as a place leaves it: its plot row, and held in the owner's furnishing inventory.
    private PlotCube Place(Vector3B position, out long itemUid) {
        itemUid = session.Item.Furnishing.AddCube(CubeItemId);
        var cube = new PlotCube(TestGameSession.Metadata(CubeItemId)) { Position = position, Type = PlotCube.CubeType.Construction };
        using (GameStorage.Request db = test.Storage.Context()) {
            cube = db.CreateCube(plot, cube)!;
        }
        cube.Position = position;
        Assert.That(session.Item.Furnishing.TryAddCube(itemUid, cube), Is.True);
        plot.Cubes[position] = cube;
        test.TakeSent();
        return cube;
    }

    private int Stored(long itemUid) {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetItem(itemUid)?.Amount ?? -1;
    }

    private string[] Sent() => test.TakeSent().Select(Convert.ToHexString).ToArray();
    private string Error(UgcMapError error) =>
        Convert.ToHexString(CubePacket.EditError(CubePacket.Edit.Remove, error, session.Player.ObjectId).ToArray());

    [Test]
    public void Remove_GivesTheCubeBack_InMemoryAndInTheStore() {
        var position = new Vector3B(-1, -1, 1);
        PlotCube cube = Place(position, out long uid);
        int held = session.Item.Furnishing.GetItem(CubeItemId)!.Amount;

        Assert.That(session.Housing.TryRemoveCube(plot, position, out PlotCube? removed), Is.True);

        Assert.That(removed, Is.SameAs(cube));
        Assert.That(plot.Cubes, Does.Not.ContainKey(position));
        Assert.That(session.Item.Furnishing.GetItem(CubeItemId)!.Amount, Is.EqualTo(held + 1));
        Assert.That(Stored(uid), Is.EqualTo(held + 1));
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.GetCube(cube.Id), Is.Null);
    }

    [Test]
    public void Remove_OfAPositionWithNoCube_AnswersAnError_AndChangesNothing() {
        Place(new Vector3B(-1, -1, 1), out long uid);
        int held = session.Item.Furnishing.GetItem(CubeItemId)!.Amount;
        int storedBefore = Stored(uid);

        Assert.That(session.Housing.TryRemoveCube(plot, new Vector3B(-2, -2, 1), out _), Is.False);

        Assert.That(Sent(), Is.EqualTo(new[] { Error(UgcMapError.s_ugcmap_no_cube_to_remove) }));
        Assert.That(plot.Cubes, Contains.Key(new Vector3B(-1, -1, 1)));
        Assert.That(session.Item.Furnishing.GetItem(CubeItemId)!.Amount, Is.EqualTo(held));
        Assert.That(Stored(uid), Is.EqualTo(storedBefore));
    }

    [Test]
    public void Remove_TwiceAtTheSamePosition_GivesTheCubeBackOnce() {
        var position = new Vector3B(-1, -1, 1);
        Place(position, out long uid);
        int held = session.Item.Furnishing.GetItem(CubeItemId)!.Amount;

        session.Housing.TryRemoveCube(plot, position, out _);
        test.TakeSent();
        Assert.That(session.Housing.TryRemoveCube(plot, position, out _), Is.False);

        Assert.That(Sent(), Is.EqualTo(new[] { Error(UgcMapError.s_ugcmap_no_cube_to_remove) }));
        Assert.That(session.Item.Furnishing.GetItem(CubeItemId)!.Amount, Is.EqualTo(held + 1));
        Assert.That(Stored(uid), Is.EqualTo(held + 1));
    }

    [Test]
    public void Remove_WhenTheWriteFails_LeavesTheCubePlacedAndTheStackAsItWas() {
        var position = new Vector3B(-1, -1, 1);
        PlotCube cube = Place(position, out long uid);
        int held = session.Item.Furnishing.GetItem(CubeItemId)!.Amount;
        int storedBefore = Stored(uid);
        test.FailSave = _ => true;

        bool removed = session.Housing.TryRemoveCube(plot, position, out _);
        test.FailSave = null;

        Assert.That(removed, Is.False);
        Assert.That(Sent(), Does.Contain(Error(UgcMapError.s_ugcmap_db)));
        Assert.That(plot.Cubes[position], Is.SameAs(cube));
        Assert.That(session.Item.Furnishing.GetItem(CubeItemId)!.Amount, Is.EqualTo(held));
        Assert.That(Stored(uid), Is.EqualTo(storedBefore));
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.GetCube(cube.Id), Is.Not.Null);
    }

    // The cube's storage stack is already at its largest (and no other stack takes it), so the storage cannot take it
    // back: the cube stays placed with its row and nothing is lost.
    [Test]
    public void Remove_WithTheStorageStackFull_LeavesTheCubePlaced_AndLosesNothing() {
        var position = new Vector3B(-1, -1, 1);
        PlotCube cube = Place(position, out long uid);
        Maple2.Model.Game.Item stack = session.Item.Furnishing.GetItem(CubeItemId)!;
        stack.Amount = stack.Metadata.Property.SlotMax;
        int held = stack.Amount;
        int storedBefore = Stored(uid);

        Assert.That(session.Housing.TryRemoveCube(plot, position, out PlotCube? removed), Is.False);

        Assert.That(removed, Is.Null);
        Assert.That(Sent(), Is.EqualTo(new[] { Error(UgcMapError.s_ugcmap_cant_be_removed) }));
        Assert.That(plot.Cubes[position], Is.SameAs(cube));
        Assert.That(session.Item.Furnishing.GetItem(CubeItemId)!.Amount, Is.EqualTo(held));
        Assert.That(Stored(uid), Is.EqualTo(storedBefore));
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.GetCube(cube.Id), Is.Not.Null);
    }

    [Test]
    public void Remove_OfACubeWithItsOwnExpiry_JoinsTheEmptyStack() {
        var position = new Vector3B(-1, -1, 1);
        PlotCube cube = Place(position, out _);
        cube.ExpiryTime = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds();

        Assert.That(session.Housing.TryRemoveCube(plot, position, out _), Is.True);

        Assert.That(plot.Cubes, Does.Not.ContainKey(position));
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.GetCube(cube.Id), Is.Null);
    }

    // What a mannequin wears is given back with the cube: a cube whose row stays gives nothing out.
    [TestCase(true)]
    [TestCase(false)]
    public void Remove_ADressedMannequin_ItsItemGoesOnlyWithTheCube(bool stored) {
        const int topItem = 11400001;
        var position = new Vector3B(-1, -1, 1);
        PlotCube cube = Place(position, out _);
        ItemMetadata top = TestGameSession.Metadata(topItem, EquipSlot.CL);
        test.Register(top);
        long worn;
        using (GameStorage.Request db = test.Storage.Context()) {
            worn = db.CreateItem(cube.Id, new Maple2.Model.Game.Item(top) { Group = ItemGroup.FittingDoll, Slot = (short) EquipSlot.CL })!.Uid;
        }
        FieldManager field = session.Field!;
        FieldInfo dolls = typeof(FieldManager).GetField("fittingDolls", BindingFlags.Instance | BindingFlags.NonPublic)!;
        dolls.SetValue(field, Activator.CreateInstance(dolls.FieldType)); // the test's field is made without it
        cube.Interact = new InteractCube("func_cube_doll", new FunctionCubeMetadata(1001, 0, default, default, InteractCubeControlType.None, [], 0, null) {
            FittingDoll = new FunctionCubeMetadata.FittingDollData(Gender.Male, 0),
        }, null, null);
        field.Players[session.Player.ObjectId] = session.Player; // hears what the field sends
        field.AddFieldFunctionInteract(cube, plot, announce: false);
        // The delete of the cube's row is what fails, the last write of the return.
        test.FailSave = stored ? null : context => context.ChangeTracker.Entries<Maple2.Database.Model.UgcMapCube>()
            .Any(entry => entry.State == Microsoft.EntityFrameworkCore.EntityState.Deleted);

        test.TakeSent();

        bool removed = session.Housing.TryRemoveCube(plot, position, out _);
        test.FailSave = null;

        Assert.That(removed, Is.EqualTo(stored));
        Assert.That(session.Item.Inventory.Get(worn) != null, Is.EqualTo(stored));
        Assert.That(field.GetFittingDoll(cube.Id) != null, Is.EqualTo(!stored));
        if (!stored) { // the client gives a doll only to a cube it makes
            FieldFittingDoll doll = field.GetFittingDoll(cube.Id)!;
            Assert.That(SentOf(CubePacket.RemoveCube(session.Player.ObjectId, position), FittingDollPacket.Load(doll, doll.Items.Values),
                CubePacket.PlaceCube(session.Player.ObjectId, plot, cube)), Is.EqualTo(new[] { 0, 1, 2 }));
        }
    }

    // Which of the packets each sent one is, in the order they went out.
    private int[] SentOf(params ByteWriter[] packets) {
        List<string> wanted = packets.Select(packet => Convert.ToHexString(packet.ToArray())).ToList();
        return test.TakeSent().Select(packet => wanted.IndexOf(Convert.ToHexString(packet))).Where(index => index >= 0).ToArray();
    }

    // What a cube has on the field (a portal, a function) goes with the cube: it stays while the cube stays.
    [TestCase(true)]
    [TestCase(false)]
    public void Remove_ACubeWithAPortal_ItGoesOnlyWithTheCube(bool stored) {
        var position = new Vector3B(-1, -1, 1);
        PlotCube cube = Place(position, out _);
        FieldManager field = session.Field!;
        FieldInfo dolls = typeof(FieldManager).GetField("fittingDolls", BindingFlags.Instance | BindingFlags.NonPublic)!;
        dolls.SetValue(field, Activator.CreateInstance(dolls.FieldType)); // the test's field is made without it
        FieldPortal portal = field.SpawnPortal(new Portal(500, field.MapId, -1, default, PortalActionType.Interact, new Vector3(-150, -150, 150),
            Vector3.Zero, new Vector3(75, 75, 75), 0, 0, true, false, true));
        var interact = new InteractCube("func_cube_portal", new FunctionCubeMetadata(1001, 0, default, default, InteractCubeControlType.None, [], 0, null),
            new CubePortalSettings { PortalObjectId = portal.ObjectId }, null);
        cube.Interact = interact;
        field.AddFieldFunctionInteract(cube, plot, announce: false);
        test.FailSave = stored ? null : _ => true;

        bool removed = session.Housing.TryRemoveCube(plot, position, out _);
        test.FailSave = null;

        Assert.That(removed, Is.EqualTo(stored));
        Assert.That(field.GetPortals().Any(entry => entry.ObjectId == portal.ObjectId), Is.EqualTo(!stored));
        Assert.That(field.TryGetFieldFunctionInteract(interact.Id) != null, Is.EqualTo(!stored));
    }
}
