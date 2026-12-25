using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Model.Common;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A liftable put down in a map with plots, and a player who enters later. The client ties the liftable to its cube only
// while it makes that cube (CubeMapInformationService::FUN_1410cf5c0, cubemapinformationservice_3.cpp:5689), which is
// before it asks for the field: the liftable came after that, so the player saw the cube and could not lift it.
// The item is made up.
public class LiftableEntryTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Item = 30000031;
    private static readonly Vector3B Cell = new(3, 4, 1), OtherCell = new(5, 4, 1);

    private TestGameSession test = null!;
    private GameSession Session => test.Session;
    private FieldManager Field => test.Session.Field!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(Item));
        test.SetTable(new InsigniaTable(new Dictionary<int, InsigniaTable.Entry>()));
        test.Start();
        FieldEntryTests.Prepare(Session);
        FieldEntryTests.Complete(Field);
        typeof(MapEntityMetadata).GetField("<LiftableTargetBoxes>k__BackingField", Any)!.SetValue(Field.Entities,
            new Dictionary<Vector3B, LiftableTargetBox>());
        Field.Plots[0] = new Plot(new UgcMapGroup(0, 0, 0, new UgcMapGroup.Cost(0, 0, 0), new UgcMapGroup.Cost(0, 0, 0),
            new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0)));
        Session.Player.Position = new Vector3B(4, 4, 1); // beside both cells
        test.TakeSent();
    }

    private static string Id(Vector3B cell) => $"4_{cell.ConvertToInt()}";

    private FieldLiftable PutDown(Vector3B cell) {
        var cube = new LiftableCube(new Liftable(Item, 1, 60000, 0, 60000, "", "", "", "", false, Vector3.Zero, Vector3.Zero));
        Session.HeldCube = cube;
        Field.PlaceCube(Session, cube, cell, 90);
        Assert.That(Field.TryGetLiftable(Id(cell), out FieldLiftable? lift), Is.True);
        return lift!;
    }

    // The player is on its way in: what the field sends its players does not reach it yet.
    private void Arrive() {
        Field.Players.TryRemove(Session.Player.ObjectId, out _);
        test.TakeSent();
    }

    private List<string> Load() {
        new LoadUgcMapHandler { GameStorage = test.Storage }.Handle(Session, TestGameSession.Packet(writer => writer.WriteInt(GameSession.FIELD_KEY)));
        return Sent();
    }

    private List<string> Enter() {
        Field.OnAddPlayer(Session.Player);
        return Sent().Where(packet => packet.StartsWith(Op(SendOp.Liftable)) || packet.StartsWith(Op(SendOp.ResponseCube)))
            .Where(packet => packet != Hex(LiftablePacket.Update([]))).ToList();
    }

    private List<string> Sent() => test.TakeSent().Select(Convert.ToHexString).ToList();
    private static string Op(SendOp op) => Convert.ToHexString(BitConverter.GetBytes((ushort) op));
    private static string Hex(ByteWriter writer) => Convert.ToHexString(writer.ToArray());

    [Test]
    public void ALiftablePutDownBefore_ComesOnceAndBeforeTheCubes() {
        FieldLiftable first = PutDown(Cell), second = PutDown(OtherCell);
        Arrive();

        List<string> load = Load();
        List<string> entry = Enter();

        int cubes = load.FindIndex(packet => packet.StartsWith(Op(SendOp.LoadCubes)) && packet.Contains(Item.ToLittleHex()));
        Assert.Multiple(() => {
            Assert.That(cubes, Is.GreaterThan(0));
            Assert.That(load.Take(cubes), Does.Contain(Hex(LiftablePacket.Add(first))).And.Contain(Hex(LiftablePacket.Add(second))));
            Assert.That(load.Count(packet => packet.StartsWith(Op(SendOp.Liftable))), Is.EqualTo(2));
            Assert.That(entry, Is.Empty, "none a second time");
        });
    }

    // Between the map load and the entry the player is told nothing: the entry brings it, cube and all.
    [Test]
    public void ALiftablePutDownWhileThePlayerLoads_ComesAtTheEntry() {
        Arrive();
        Load();
        FieldLiftable lift = PutDown(Cell);
        test.TakeSent();

        List<string> entry = Enter();

        Assert.Multiple(() => {
            Assert.That(entry, Has.Count.EqualTo(3));
            Assert.That(entry.First(), Is.EqualTo(Hex(LiftablePacket.Add(lift))));
            Assert.That(entry.ElementAtOrDefault(1), Does.StartWith(Op(SendOp.ResponseCube) + "0A00").And.Contain(Item.ToLittleHex()));
            Assert.That(entry.Last(), Is.EqualTo(Hex(LiftablePacket.Update(lift))));
        });
    }

    [Test]
    public void ALiftableTakenWhileThePlayerLoads_IsTakenOffAtTheEntry() {
        FieldLiftable lift = PutDown(Cell);
        Arrive();
        Load();
        Assert.That(lift.Pickup(), Is.Not.Null);
        test.TakeSent();

        Assert.That(Enter(), Is.EqualTo(new[] {
            Hex(CubePacket.RemoveCube(lift.ObjectId, lift.Position)), Hex(LiftablePacket.Remove(Id(Cell))),
        }));
    }

    // The id is the cell's: another liftable on the cell is not the one the load brought.
    [Test]
    public void AnotherLiftableOnTheCellWhileThePlayerLoads_ReplacesTheLoadedOne() {
        FieldLiftable lift = PutDown(Cell);
        Arrive();
        Load();
        lift.Pickup();
        FieldLiftable other = PutDown(Cell);
        test.TakeSent();

        List<string> entry = Enter();

        Assert.Multiple(() => {
            Assert.That(entry, Has.Count.EqualTo(5));
            Assert.That(entry.ElementAtOrDefault(1), Is.EqualTo(Hex(LiftablePacket.Remove(Id(Cell)))));
            Assert.That(entry.ElementAtOrDefault(2), Is.EqualTo(Hex(LiftablePacket.Add(other))));
        });
    }

    // The client waits for as many cubes as the load says before it asks for the field.
    [Test]
    public void ACubeWithoutItsLiftable_IsNeitherCountedNorLoaded() {
        PutDown(OtherCell);
        Field.Plots[0].Cubes[Cell] = new PlotCube(TestGameSession.Metadata(Item)) { Position = Cell, Type = PlotCube.CubeType.Liftable };
        Arrive();

        Assert.That(Load(), Does.Contain(Hex(LoadUgcMapPacket.Load(1))));
    }

    [Test]
    public void ALiftablePutDownAtTheMomentOfAnEntry_ComesOnce() {
        for (int i = 0; i < 300; i++) {
            Arrive();
            Load();
            FieldLiftable? lift = null;
            Task put = Task.Run(() => lift = PutDown(Cell));
            Field.OnAddPlayer(Session.Player);
            put.Wait();

            Assert.That(Sent().Count(packet => packet == Hex(LiftablePacket.Add(lift!))), Is.EqualTo(1), $"entry {i}");
            Field.RemoveLiftable(Id(Cell));
        }
    }

    // The entry sends the state of the map's own liftables, those that never run out. One put down at that moment had no
    // time to run out yet and went with them, to a client that had not got it.
    [Test]
    public void ALiftablePutDown_IsNeverSeenWithoutItsTime() {
        bool done = false;
        int unfinished = 0;
        Task look = Task.Run(() => {
            while (!Volatile.Read(ref done)) {
                unfinished += Field.EnumerateLiftables().Count(lift => lift.FinishTick == 0 || lift.Count != 1);
            }
        });
        for (int i = 0; i < 20000; i++) {
            PutDown(Cell);
            Field.RemoveLiftable(Id(Cell));
            test.TakeSent();
        }
        Volatile.Write(ref done, true);
        look.Wait();

        Assert.That(unfinished, Is.Zero);
    }

    [Test]
    public void TwoPlayersAtOneLiftable_OnlyOneLiftsIt() {
        for (int i = 0; i < 2000; i++) {
            FieldLiftable lift = PutDown(Cell);
            LiftableCube?[] taken = new LiftableCube?[2];
            using var start = new Barrier(2);
            Parallel.Invoke(new ParallelOptions { MaxDegreeOfParallelism = 2 }, () => Take(0), () => Take(1));
            void Take(int player) {
                start.SignalAndWait(1000);
                taken[player] = lift.Pickup();
            }

            Assert.That(taken.Count(cube => cube != null), Is.EqualTo(1), $"try {i}");
            test.TakeSent();
        }
    }

    // A liftable that is gone runs out: the one put down on its cell since stays.
    [Test]
    public void ATakenLiftableRunningOut_LeavesTheNextOneOnItsCell() {
        FieldLiftable lift = PutDown(Cell);
        lift.Pickup();
        FieldLiftable next = PutDown(Cell);

        lift.Update(lift.FinishTick + 1);

        Assert.Multiple(() => {
            Assert.That(Field.TryGetLiftable(Id(Cell), out FieldLiftable? standing) ? standing : null, Is.SameAs(next));
            Assert.That(Field.Plots[0].Cubes, Does.ContainKey(Cell));
        });
    }
}

internal static class LittleHex {
    public static string ToLittleHex(this int value) => Convert.ToHexString(BitConverter.GetBytes(value));
}
