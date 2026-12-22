using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// The cubes of a plot are read by any thread (a player entering, a settings dialog, the score, the field's maids) while
// the owner or a build helper builds in a session of its own. Before, the cubes were a plain Dictionary: a reader that
// was not under the plot's edit lock threw "Collection was modified" when a cube was placed at that moment.
public class PlotCubesReadTests {
    private const int Standing = 300;
    private static readonly Vector3B PortalCell = new(1, 1, 1);

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Plot plot = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
    }

    private void StandAtHome() => Fill(test.EnterHome());

    private void StandOutdoors() {
        test.EnterMap(TestGameSession.Map(2000902));
        var outdoor = new Plot(new UgcMapGroup(1, 0, 0, new UgcMapGroup.Cost(0, 0, 0), new UgcMapGroup.Cost(0, 0, 0),
            new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0))) { Number = 1, MapId = 2000902 };
        session.Field!.Plots[1] = outdoor;
        Fill(outdoor);
    }

    private void Fill(Plot filled) {
        plot = filled;
        PlotCube portal = Cube(PortalCell, 1);
        portal.Interact = new InteractCube(PortalCell, new FunctionCubeMetadata(Constant.InteriorPortalCubeId, 0, ConfigurableCubeType.UGCPortal,
            InteractCubeState.Available, InteractCubeControlType.None, [], 0, null));
        plot.Cubes.Add(PortalCell, portal);
        for (int i = 0; i < Standing; i++) {
            var cell = new Vector3B(i % 20, 2 + i / 20, 2);
            plot.Cubes.Add(cell, Cube(cell, 10 + i));
        }
    }

    private static PlotCube Cube(Vector3B cell, long id) {
        return new PlotCube(TestGameSession.Metadata(50100000), id) { Position = cell, Type = PlotCube.CubeType.Construction };
    }

    private Action Reader(string reader) {
        switch (reader) {
            case "a player loads the map":
                StandOutdoors();
                var handler = new LoadUgcMapHandler { GameStorage = test.Storage };
                return () => handler.Handle(session, TestGameSession.Packet(writer => writer.WriteInt(GameSession.FIELD_KEY)));
            case "the field's maids":
                StandOutdoors();
                return () => session.Field!.SyncMaids();
            case "the decoration score":
                StandAtHome();
                return () => HousingManager.DecorationScore(plot);
            case "the settings of a portal":
                StandAtHome();
                return () => new HomeActionHandler().Handle(session, TestGameSession.Packet(writer => {
                    writer.WriteByte(13);
                    writer.Write<Vector3B>(PortalCell);
                }));
            case "the safe place of a home":
                StandAtHome();
                return () => session.Player.Value.Home.CalculateSafePosition(plot.Cubes.Values.ToList());
            default:
                throw new ArgumentException(reader);
        }
    }

    [TestCase("a player loads the map")]
    [TestCase("the field's maids")]
    [TestCase("the decoration score")]
    [TestCase("the settings of a portal")]
    [TestCase("the safe place of a home")]
    public void WhileAnotherPlayerBuilds_TheCubesAreRead(string reader) {
        Action read = Reader(reader);
        bool stop = false;
        int built = 0;
        var builder = new Thread(() => {
            while (!Volatile.Read(ref stop)) {
                var cell = new Vector3B(built % 20, 0, 5 + built % 7);
                lock (plot.EditLock) {
                    if (!plot.Cubes.Remove(cell)) {
                        plot.Cubes.Add(cell, Cube(cell, 5000 + built % 140));
                    }
                }
                built++;
            }
        });
        builder.Start();
        try {
            Assert.DoesNotThrow(() => {
                DateTime end = DateTime.UtcNow.AddMilliseconds(400);
                int reads = 0;
                do {
                    read();
                    if (++reads % 50 == 0) {
                        test.TakeSent();
                    }
                } while (reads < 50 || DateTime.UtcNow < end);
            });
        } finally {
            Volatile.Write(ref stop, true);
            builder.Join();
        }
        Assert.That(built, Is.GreaterThan(0));
    }

    // A reader has the cubes of one moment: what is built while it goes through them is in the next read.
    [Test]
    public void ACubePlacedDuringARead_IsInTheNextRead() {
        StandAtHome();
        var cell = new Vector3B(0, 0, 9);
        int count = plot.Cubes.Count;

        int read = 0;
        Assert.DoesNotThrow(() => {
            foreach (PlotCube _ in plot.Cubes.Values) {
                if (read++ == 0) {
                    plot.Cubes.Add(cell, Cube(cell, 9000));
                }
            }
        });

        Assert.Multiple(() => {
            Assert.That(read, Is.EqualTo(count));
            Assert.That(plot.Cubes.Values.Count(), Is.EqualTo(count + 1));
            Assert.That(plot.Cubes.Values.Last().Position, Is.EqualTo(cell), "in the order of placing");
        });
    }

    // A liftable put down is a cube of plot 0: its removal waits for an edit of that plot, as every change of cubes does.
    [Test]
    public void ALiftableTakenOff_WaitsForAnEditOfItsPlot() {
        StandOutdoors();
        FieldManager field = session.Field!;
        var liftables = typeof(FieldManager).GetField("fieldLiftables", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        if (liftables.GetValue(field) == null) {
            liftables.SetValue(field, Activator.CreateInstance(liftables.FieldType));
        }
        const string entityId = "plotcubesreadtest000000000000001";
        field.Plots[0] = plot;
        FieldLiftable liftable = field.AddLiftable(entityId, new Liftable(30000001, 1, 0, 60000, 0, "0", "", "0", "0", false, Vector3.Zero, Vector3.Zero))!;
        liftable.Position = PortalCell;

        Task<bool> removal;
        lock (plot.EditLock) {
            removal = Task.Run(() => field.RemoveLiftable(entityId));
            Assert.That(removal.Wait(200), Is.False, "the plot is being edited");
            Assert.That(plot.Cubes.ContainsKey(PortalCell), Is.True);
        }
        Assert.That(removal.Wait(TimeSpan.FromSeconds(10)) && removal.Result, Is.True);
        Assert.That(plot.Cubes.ContainsKey(PortalCell), Is.False);
    }
}
