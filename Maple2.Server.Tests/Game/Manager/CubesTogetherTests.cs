using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Caching;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;
using UgcMap = Maple2.Database.Model.UgcMap;
using UgcMapCube = Maple2.Database.Model.UgcMapCube;

namespace Maple2.Server.Tests.Game.Manager;

// A layout apply and a clear store all their cubes in one transaction, with a few saves however many cubes there are.
// When that store is refused, nothing of it stays and the cubes go one by one, so one bad row does not hold back the
// rest. The plot, the storage stacks, the rows and the mesos agree in every case. The item ids are made up.
public class CubesTogetherTests {
    private const int First = 50420001, Second = 50420002, Price = 10;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private RequestCubeHandler handler = null!;
    private Plot plot = null!;
    private ItemMetadata first = null!, second = null!;

    private static ItemMetadata Furniture(int id) => TestGameSession.Metadata(id) with {
        Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false),
        Install = new ItemMetadataInstall(true, 0, 0, false, MapAttribute.none),
    };

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        test.SetTable(new FurnishingShopTable(new Dictionary<int, FurnishingShopTable.Entry> {
            [First] = new(First, true, FurnishingCurrencyType.Meso, Price),
            [Second] = new(Second, true, FurnishingCurrencyType.Meso, Price),
        }));
        first = Furniture(First);
        second = Furniture(Second);
        test.Register(first, second);
        test.Start();
        session.Housing.InitNewHome("home", null);
        session.Player.Value.Home.SetArea(10);
        session.Player.Value.Home.SetHeight(4);
        session.Currency.Meso = 10_000;
        plot = test.EnterHome();
        session.Field!.Players.Clear();
        typeof(GameSession).GetField("<SeatRelease>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, new SeatReleaseEcho());
        handler = new RequestCubeHandler { TableMetadata = test.TableMetadata };
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() {
        test.FailSave = null;
        DatabaseRequest<Ms2Context>.CommitFault = null;
    }

    // The next commit lands and its answer is lost.
    private static void LoseTheAnswer() {
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                throw new InvalidOperationException("the commit's answer was lost");
            }
        };
    }

    // The next commit's answer is lost, and the database cannot be asked whether it landed.
    private void LoseTheEnd() {
        LoseTheAnswer();
        session.MarkReadFault = () => throw new InvalidOperationException("the row cannot be read");
    }

    // The session is ended on another thread (the caller holds the plot's lock).
    private bool Ended() => SpinWait.SpinUntil(() => (int) typeof(Maple2.Server.Core.Network.Session)
        .GetField("disconnecting", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)! == 1, TimeSpan.FromSeconds(5));

    private string DbError(CubePacket.Edit edit) => Convert.ToHexString(CubePacket.EditError(edit, UgcMapError.s_ugcmap_db, session.Player.ObjectId).ToArray());
    private int Sent(string packet) => test.TakeSent().Count(sent => Convert.ToHexString(sent) == packet);

    // count cubes, the two items by turns.
    private HomeLayout Layout(int count) => new(1, "layout", 10, 4, DateTimeOffset.UtcNow, Enumerable.Range(0, count)
        .Select(i => new PlotCube(i % 2 == 0 ? first : second, 0) {
            Position = new Vector3B(-(i % 10), -(i / 10), 1),
            Type = PlotCube.CubeType.Default,
        }).ToList());

    private void Stock(int itemId, int amount) {
        for (int i = 0; i < amount; i++) {
            session.Item.Furnishing.AddCube(itemId);
        }
    }

    private void Apply(int count) => session.Housing.ApplyLayout(plot, Layout(count), isBlueprint: true);
    private void Clear() => handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(31)));

    private int Held(int itemId) => session.Item.Furnishing.GetItem(itemId)?.Amount ?? 0;

    private int Stored(int itemId) {
        using var context = new Ms2Context(test.Options);
        return context.Item.Where(row => row.ItemId == itemId).Sum(row => row.Amount);
    }

    private long[] Rows() {
        using var context = new Ms2Context(test.Options);
        return context.UgcMapCube.Where(row => row.UgcMapId == plot.Id).Select(row => row.Id).OrderBy(id => id).ToArray();
    }

    private long[] Placed() => plot.Cubes.Values.Select(cube => cube.Id).OrderBy(id => id).ToArray();

    private int CountSaves(Action action) {
        int saves = 0;
        test.FailSave = _ => {
            saves++;
            return false;
        };
        action();
        test.FailSave = null;
        return saves;
    }

    // Refuses a save that has more than one cube row in this state, so only the store of many cubes fails.
    private void RefuseTogether(EntityState state) =>
        test.FailSave = context => context.ChangeTracker.Entries<UgcMapCube>().Count(entry => entry.State == state) > 1;

    [Test]
    public void Apply_NeedsNoMoreSavesForMoreCubes() {
        Stock(First, 30);
        Stock(Second, 30);

        int saves = CountSaves(() => Apply(60));

        Assert.Multiple(() => {
            Assert.That(saves, Is.LessThan(10));
            Assert.That(plot.Cubes, Has.Count.EqualTo(60));
            Assert.That(Rows(), Is.EqualTo(Placed()));
            Assert.That((Held(First), Held(Second)), Is.EqualTo((0, 0)));
            Assert.That((Stored(First), Stored(Second)), Is.EqualTo((0, 0)));
            Assert.That(session.Currency.Meso, Is.EqualTo(10_000));
        });
    }

    [Test]
    public void Clear_NeedsNoMoreSavesForMoreCubes() {
        Stock(First, 30);
        Stock(Second, 30);
        Apply(60);

        int saves = CountSaves(Clear);

        Assert.Multiple(() => {
            Assert.That(saves, Is.LessThan(10));
            Assert.That(plot.Cubes, Is.Empty);
            Assert.That(Rows(), Is.Empty);
            Assert.That((Held(First), Held(Second)), Is.EqualTo((30, 30)));
            Assert.That((Stored(First), Stored(Second)), Is.EqualTo((30, 30)));
        });
    }

    // Three pieces of the first item for five cubes of it: the three are used and only the other cubes are bought.
    // Each change copies the plot's cubes for the maids' walk, so a clear that marks one for every cube slows down with
    // the square of the cubes.
    [Test]
    public void Clear_ChangesThePlotOnce() {
        Apply(20);
        int before = plot.CubeVersion;

        Clear();

        Assert.That(plot.Cubes, Is.Empty);
        Assert.That(plot.WalkSpace.Cubes, Is.Empty);
        Assert.That(plot.CubeVersion, Is.EqualTo(before + 1));
    }

    // A cube another thread puts on the plot while it holds the plot's lock is there when the clear picks its cubes.
    [Test]
    public void Clear_TakesTheCubeAHelperIsPlacing() {
        Apply(2);
        PlotCube moved = plot.Cubes.Values.First();
        Thread clear;
        lock (plot.EditLock) {
            clear = new Thread(Clear);
            clear.Start();
            Assert.That(SpinWait.SpinUntil(() => (clear.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5)), Is.True);
            plot.Cubes.Remove(moved.Position);
            moved.Position = new Vector3B(-9, -9, 2);
            plot.Cubes[moved.Position] = moved;
        }
        Assert.That(clear.Join(TimeSpan.FromSeconds(10)), Is.True);

        Assert.That(plot.Cubes, Is.Empty);
        Assert.That(Rows(), Is.Empty);
    }

    [Test]
    public void Apply_UsesTheStoredPieces_AndBuysTheRest() {
        Stock(First, 3);

        Apply(10);

        Assert.Multiple(() => {
            Assert.That(plot.Cubes, Has.Count.EqualTo(10));
            Assert.That(Rows(), Is.EqualTo(Placed()));
            Assert.That(session.Currency.Meso, Is.EqualTo(10_000 - 7 * Price));
            Assert.That((Held(First), Held(Second)), Is.EqualTo((0, 0)));
        });
    }

    [Test]
    public void Apply_NotStoredTogether_PlacesTheCubesOneByOne_AndTakesTheMesosOnce() {
        Stock(First, 3);
        RefuseTogether(EntityState.Added);

        Apply(10);

        Assert.Multiple(() => {
            Assert.That(plot.Cubes, Has.Count.EqualTo(10));
            Assert.That(Rows(), Is.EqualTo(Placed()));
            Assert.That(session.Currency.Meso, Is.EqualTo(10_000 - 7 * Price));
            Assert.That((Held(First), Held(Second)), Is.EqualTo((0, 0)));
        });
    }

    // The rows of the second item are refused: its cubes are not placed and cost nothing, the first item's are placed.
    [Test]
    public void Apply_WithARefusedRow_PlacesTheOtherCubes() {
        test.FailSave = context => context.ChangeTracker.Entries<UgcMapCube>()
            .Any(entry => entry.State == EntityState.Added && entry.Entity.ItemId == Second);

        Apply(10);

        Assert.Multiple(() => {
            Assert.That(plot.Cubes.Values.Select(cube => cube.ItemId), Is.EqualTo(Enumerable.Repeat(First, 5)));
            Assert.That(Rows(), Is.EqualTo(Placed()));
            Assert.That(session.Currency.Meso, Is.EqualTo(10_000 - 5 * Price));
        });
    }

    [Test]
    public void Clear_NotStoredTogether_ReturnsTheCubesOneByOne() {
        Stock(First, 5);
        Stock(Second, 5);
        Apply(10);
        RefuseTogether(EntityState.Deleted);

        Clear();

        Assert.Multiple(() => {
            Assert.That(plot.Cubes, Is.Empty);
            Assert.That(Rows(), Is.Empty);
            Assert.That((Held(First), Held(Second)), Is.EqualTo((5, 5)));
            Assert.That((Stored(First), Stored(Second)), Is.EqualTo((5, 5)));
        });
    }

    [Test]
    public void Clear_WithEverySaveRefused_LeavesTheCubesPlaced() {
        Stock(First, 5);
        Stock(Second, 5);
        Apply(10);
        long[] placed = Placed();
        test.FailSave = _ => true;

        Clear();

        Assert.Multiple(() => {
            Assert.That(Placed(), Is.EqualTo(placed));
            Assert.That(Rows(), Is.EqualTo(placed));
            Assert.That((Held(First), Held(Second)), Is.EqualTo((0, 0)));
        });
    }

    // The rows are there, so the apply was stored: the cubes stay placed and the pieces stay used.
    [Test]
    public void Apply_WhoseAnswerIsLost_IsKept() {
        Stock(First, 5);
        Stock(Second, 5);
        LoseTheAnswer();

        Apply(10);

        Assert.Multiple(() => {
            Assert.That(plot.Cubes, Has.Count.EqualTo(10));
            Assert.That(Rows(), Is.EqualTo(Placed()));
            Assert.That((Held(First), Held(Second)), Is.EqualTo((0, 0)));
            Assert.That(session.SavePurchase(), Is.True, "the session stores on");
        });
    }

    [Test]
    public void Clear_WhoseAnswerIsLost_IsKept() {
        Stock(First, 5);
        Stock(Second, 5);
        Apply(10);
        LoseTheAnswer();

        Clear();

        Assert.Multiple(() => {
            Assert.That(plot.Cubes, Is.Empty);
            Assert.That(Rows(), Is.Empty);
            Assert.That((Held(First), Held(Second)), Is.EqualTo((5, 5)));
            Assert.That((Stored(First), Stored(Second)), Is.EqualTo((5, 5)));
        });
    }

    // The database holds the ten cubes and no pieces, memory has the pieces back. Written later, the pieces would be
    // there twice: nothing more of the session is stored, no cube is tried one by one, and the player is told.
    [Test]
    public void Apply_WithAnUnknownEnd_EndsTheSession_AndStoresNothingMore() {
        Stock(First, 5);
        Stock(Second, 5);
        LoseTheEnd();
        test.TakeSent();

        Apply(10);

        // In this order: TakeSent opens the test's connection again.
        Assert.That(Ended(), Is.True);
        Assert.That(Sent(DbError(CubePacket.Edit.Place)), Is.EqualTo(1));
        session.MarkReadFault = null;
        Assert.Multiple(() => {
            Assert.That(session.SavePurchase(), Is.False);
            Assert.That(session.SessionSave(), Is.False);
            Assert.That(Rows(), Has.Length.EqualTo(10));
            Assert.That((Stored(First), Stored(Second)), Is.EqualTo((0, 0)));
        });
    }

    // The other way round: the database holds the returned pieces and no cubes, memory has the cubes back.
    [Test]
    public void Clear_WithAnUnknownEnd_EndsTheSession_AndStoresNothingMore() {
        Stock(First, 5);
        Stock(Second, 5);
        Apply(10);
        LoseTheEnd();
        test.TakeSent();

        Clear();

        // In this order: TakeSent opens the test's connection again.
        Assert.That(Ended(), Is.True);
        Assert.That(Sent(DbError(CubePacket.Edit.Remove)), Is.EqualTo(1));
        session.MarkReadFault = null;
        Assert.Multiple(() => {
            Assert.That(session.SavePurchase(), Is.False);
            Assert.That(session.SessionSave(), Is.False);
            Assert.That(Rows(), Is.Empty);
            Assert.That((Stored(First), Stored(Second)), Is.EqualTo((5, 5)));
        });
    }

    // One cube (what a layout falls back to, and a build by hand) ends the same way.
    [Test]
    public void OneCube_WhoseAnswerIsLost_IsKept() {
        Stock(First, 1);
        LoseTheAnswer();
        Apply(1);
        Assert.That((plot.Cubes.Count, Rows().Length, Held(First), Stored(First)), Is.EqualTo((1, 1, 0, 0)));

        LoseTheAnswer();
        Assert.That(session.Housing.TryRemoveCube(plot, plot.Cubes.Keys.Single(), out _), Is.True);
        Assert.That((plot.Cubes.Count, Rows().Length, Held(First), Stored(First)), Is.EqualTo((0, 0, 1, 1)));
    }

    [Test]
    public void OneCubeTakenOff_WithAnUnknownEnd_EndsTheSession() {
        Stock(First, 1);
        Apply(1);
        LoseTheEnd();

        Assert.That(session.Housing.TryRemoveCube(plot, plot.Cubes.Keys.Single(), out _), Is.False);

        Assert.That(Ended(), Is.True);
        session.MarkReadFault = null;
        Assert.That(session.SavePurchase(), Is.False);
        Assert.That((Rows().Length, Stored(First)), Is.EqualTo((0, 1)));
    }

    // Ten cubes with their rows on the session's outdoor plot, in a field of its map.
    private FieldManager StandOutdoors() {
        const int mapId = 2000902;
        Stock(First, 5);
        Stock(Second, 5);
        // Placed in the home, where no tile is asked for, then the same cubes stand on an outdoor plot.
        Apply(10);
        var cubes = plot.Cubes;
        test.EnterMap(TestGameSession.Map(mapId));
        plot = new Plot(plot.Metadata) { Id = session.Player.Value.Home.Indoor.Id, MapId = mapId, Number = plot.Number, OwnerId = session.AccountId };
        // The storage reads the plot's data from the map's metadata.
        var maps = (LRUCache<int, UgcMapMetadata>) typeof(MapMetadataStorage)
            .GetField("UgcCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(test.MapMetadata)!;
        maps.AddReplace(mapId, new UgcMapMetadata(mapId, new Dictionary<int, UgcMapGroup> { [plot.Number] = plot.Metadata }));
        using (var context = new Ms2Context(test.Options)) {
            UgcMap stored = context.UgcMap.Single(row => row.Id == plot.Id);
            (stored.MapId, stored.Number) = (mapId, plot.Number);
            // The home's plot has no id here, so its cubes were stored without one.
            foreach (UgcMapCube row in context.UgcMapCube.Where(row => row.UgcMapId == 0).ToList()) {
                row.UgcMapId = plot.Id;
            }
            context.SaveChanges();
        }
        foreach ((Vector3B position, PlotCube cube) in cubes) {
            plot.Cubes.Add(position, cube);
        }
        session.Housing.SetPlot(plot);
        FieldManager field = session.Field!;
        // The cubes put back are announced in the name of the field's own actor.
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        field.Plots[plot.Number] = plot;
        test.TakeSent();
        return field;
    }

    // An outdoor plot stays in its map's memory after the session ended. Its cubes may not be the stored ones: a save
    // reads the rows first, and one that cannot read them writes nothing.
    [Test]
    public void AnOutdoorPlot_WithAnUnknownEnd_IsReadAgainBeforeItIsSaved() {
        FieldManager field = StandOutdoors();
        long[] placed = Placed();
        Assert.That(placed, Has.Length.EqualTo(10));
        LoseTheEnd();
        Assert.That(session.Housing.TryRemoveCube(plot, plot.Cubes.Keys.First(), out _), Is.False);
        Assert.That((plot.Cubes.Count, Rows().Length, plot.Unsettled), Is.EqualTo((10, 9, true)));

        Assert.That(field.SettlePlot(plot), Is.True);

        Assert.That(Placed(), Is.EqualTo(Rows()));
        Assert.That(plot.Unsettled, Is.False);

        // A place that was kept: the rows hold a cube the plot does not.
        PlotCube missing = plot.Cubes.Values.First();
        plot.Cubes.Remove(missing.Position);
        plot.Unsettled = true;
        Assert.That(field.SettlePlot(plot), Is.True);
        Assert.That(Placed(), Is.EqualTo(Rows()));
        Assert.That(Rows(), Has.Length.EqualTo(9));
    }

    // A portal cube the rows hold and the plot does not is put back with its portal, as a door home is.
    [Test]
    public void AnOutdoorPlot_ReadAgain_HasThePortalsOfItsCubes() {
        const int portalId = 50420006;
        ItemMetadata item = Furniture(portalId) with { Install = new ItemMetadataInstall(true, 0, portalId, false, MapAttribute.none) };
        test.Register(item);
        var functions = (IDictionary<int, FunctionCubeMetadata>) typeof(FunctionCubeMetadataStorage)
            .GetField("FunctionCubeMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.FunctionCubeMetadata)!;
        functions[portalId] = new FunctionCubeMetadata(portalId, 0, ConfigurableCubeType.UGCPortal, InteractCubeState.Available,
            InteractCubeControlType.None, [], 0, null);
        typeof(GameStorage).GetField("functionCubeMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Storage, session.FunctionCubeMetadata);
        Stock(portalId, 1);
        var cell = new Vector3B(-5, -5, 1);
        Assert.That(session.Housing.TryPlaceCube(new PlotCube(item, session.Item.Furnishing.GetItem(portalId)!.Uid) { Type = PlotCube.CubeType.Default },
            plot, item, cell, 0, out _), Is.True);
        FieldManager field = StandOutdoors();
        plot.Cubes.Remove(cell);
        plot.Unsettled = true;
        Assert.That(field.GetPortals(), Is.Empty);

        Assert.That(field.SettlePlot(plot), Is.True);

        FieldPortal portal = field.GetPortals().Single();
        Assert.That(plot.Cubes[cell].Interact!.PortalSettings!.PortalObjectId, Is.EqualTo(portal.ObjectId));
        Assert.That(Sent(Convert.ToHexString(PortalPacket.Add(portal).ToArray())), Is.EqualTo(1));
    }

    // The plots of a map are read again when one of them is sold, given up or runs out. Who holds a plot meanwhile (a
    // place waiting for its lock) goes on with the plot the field has, and the cubes on it stay the same objects.
    [Test]
    public void ReadAgain_ThePlotStaysTheSame_AndTakesTheStoredOwner() {
        FieldManager field = StandOutdoors();
        PlotCube[] cubes = plot.Cubes.Values.ToArray();
        long expiry = DateTimeOffset.UtcNow.AddDays(9).ToUnixTimeSeconds();
        SetRow(row => (row.OwnerId, row.Name, row.ExpiryTime) = (77, "Other", DateTimeOffset.FromUnixTimeSeconds(expiry)));

        field.UpdateAllPlots(plot.Number);

        Assert.Multiple(() => {
            Assert.That(field.Plots[plot.Number], Is.SameAs(plot));
            Assert.That((plot.OwnerId, plot.Name, plot.ExpiryTime), Is.EqualTo((77L, "Other", expiry)));
            Assert.That(plot.Cubes.Values, Is.EqualTo(cubes));
            Assert.That(test.TakeSentOps(), Has.None.EqualTo(SendOp.ResponseCube), "no cube changed");
        });

        SetRow(row => (row.OwnerId, row.Name, row.ExpiryTime) = (0, "", DateTimeOffset.MinValue));
        field.UpdateAllPlots(plot.Number);

        Assert.That((plot.OwnerId, plot.Name, plot.State), Is.EqualTo((0L, "", PlotState.Open)));
    }

    // The rows hold one cube less and the plot one less: each side takes what the database has.
    [Test]
    public void ReadAgain_TheCubesAreTheStoredOnes() {
        FieldManager field = StandOutdoors();
        PlotCube missing = plot.Cubes.Values.First(), gone = plot.Cubes.Values.Last();
        plot.Cubes.Remove(missing.Position);
        using (var context = new Ms2Context(test.Options)) {
            context.UgcMapCube.Remove(context.UgcMapCube.Single(row => row.Id == gone.Id));
            context.SaveChanges();
        }

        field.UpdateAllPlots();

        Assert.Multiple(() => {
            Assert.That(field.Plots[plot.Number], Is.SameAs(plot));
            Assert.That(Placed(), Is.EqualTo(Rows()));
            Assert.That(plot.Cubes.ContainsKey(missing.Position), Is.True);
            Assert.That(plot.Cubes.ContainsKey(gone.Position), Is.False);
            Assert.That(plot.WalkSpace.Cubes, Has.Count.EqualTo(9));
        });
    }

    // A cube this instance took off and could not delete has its row still: it is not put back.
    [Test]
    public void ReadAgain_ARowTakenOffTheInstanceStaysOff() {
        FieldManager field = StandOutdoors();
        PlotCube stray = plot.Cubes.Values.First();
        plot.Cubes.Remove(stray.Position);
        plot.StrayRows.Add(stray.Id);

        field.UpdateAllPlots();

        Assert.That(field.Plots[plot.Number], Is.SameAs(plot));
        Assert.That(plot.Cubes, Has.Count.EqualTo(9));
        Assert.That(plot.StrayRows, Is.EqualTo(new[] { stray.Id }), "the next save deletes its row");
    }

    // A builder at work on the plot while the rows are read: the cube it stores then stays.
    [Test]
    public void ReadAgain_WhileACubeIsPlaced_KeepsTheCube() {
        FieldManager field = StandOutdoors();
        PlotCube late = plot.Cubes.Values.Last();
        UgcMapCube row;
        using (var context = new Ms2Context(test.Options)) {
            row = context.UgcMapCube.AsNoTracking().Single(cube => cube.Id == late.Id);
            context.UgcMapCube.Remove(context.UgcMapCube.Single(cube => cube.Id == late.Id));
            context.SaveChanges();
        }
        plot.Cubes.Remove(late.Position);
        SetRow(stored => stored.OwnerId = 77);
        var reader = new Thread(() => field.UpdateAllPlots()) { IsBackground = true };

        lock (plot.EditLock) {
            reader.Start();
            Assert.That(SpinWait.SpinUntil(() => reader.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(10)), Is.True);
            using (var context = new Ms2Context(test.Options)) {
                context.UgcMapCube.Add(row);
                context.SaveChanges();
            }
            plot.Cubes.Add(late.Position, late);
            plot.MarkCubesChanged();
        }

        Assert.That(reader.Join(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(field.Plots[plot.Number], Is.SameAs(plot));
        Assert.That(plot.Cubes[late.Position], Is.SameAs(late));
        Assert.That(Placed(), Is.EqualTo(Rows()));
        Assert.That(plot.OwnerId, Is.EqualTo(77));
    }

    private void SetRow(Action<UgcMap> set) {
        using var context = new Ms2Context(test.Options);
        set(context.UgcMap.Single(row => row.Id == plot.Id));
        context.SaveChanges();
    }

    // Storage takes none of the first item's cubes (its stack is full and there is no other slot): those stay.
    [Test]
    public void Clear_LeavesTheCubesStorageDoesNotTake() {
        Stock(First, 5);
        Stock(Second, 5);
        Apply(10);
        Maple2.Model.Game.Item stack = session.Item.Furnishing.GetItem(First)!;
        stack.Amount = stack.Metadata.Property.SlotMax;

        Clear();

        Assert.Multiple(() => {
            Assert.That(plot.Cubes.Values.Select(cube => cube.ItemId), Is.EqualTo(Enumerable.Repeat(First, 5)));
            Assert.That(Rows(), Is.EqualTo(Placed()));
            Assert.That(Held(Second), Is.EqualTo(5));
        });
    }

    // The portals of a layout get its settings, stored with the cubes, and each its own copy: changing a portal in the
    // home changed the layout too, and the next save of the home stored that.
    [Test]
    public void Apply_CopiesThePortalSettings() {
        const int portalId = 50420003;
        var function = new FunctionCubeMetadata(portalId, 0, ConfigurableCubeType.UGCPortal, InteractCubeState.Available,
            InteractCubeControlType.None, [], 0, null);
        ItemMetadata portal = Furniture(portalId) with { Install = new ItemMetadataInstall(true, 0, portalId, false, MapAttribute.none) };
        test.Register(portal);
        var functions = (IDictionary<int, FunctionCubeMetadata>) typeof(FunctionCubeMetadataStorage)
            .GetField("FunctionCubeMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.FunctionCubeMetadata)!;
        functions[portalId] = function;
        typeof(GameStorage).GetField("functionCubeMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Storage, session.FunctionCubeMetadata);
        Stock(portalId, 1);
        Stock(First, 1);
        HomeLayout layout = Layout(1);
        var cell = new Vector3B(-5, -5, 1);
        var source = new PlotCube(portal, 0) { Position = cell, Type = PlotCube.CubeType.Default, Interact = new InteractCube(cell, function) };
        source.Interact.PortalSettings = new CubePortalSettings { PortalName = "north", DestinationTarget = "south" };
        layout.Cubes.Add(source);

        session.Housing.ApplyLayout(plot, layout, isBlueprint: true);

        CubePortalSettings placed = plot.Cubes[cell].Interact!.PortalSettings!;
        Assert.That((placed.PortalName, placed.DestinationTarget), Is.EqualTo(("north", "south")));
        using var context = new Ms2Context(test.Options);
        Assert.That(context.UgcMapCube.Single(row => row.ItemId == portalId).Interact?.PortalSettings?.PortalName, Is.EqualTo("north"));

        placed.PortalName = "changed";
        Assert.That(source.Interact.PortalSettings.PortalName, Is.EqualTo("north"));
    }

    // A portal cube that was not taken up before the apply has its portal once afterwards: its first one stayed beside
    // the new one.
    [Test]
    public void Apply_LeavesOnePortalPerPortalCube() {
        typeof(FieldManager).GetField("fieldPortals", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session.Field, new System.Collections.Concurrent.ConcurrentDictionary<int, FieldPortal>());
        var cell = new Vector3B(-5, -5, 1);
        plot.Cubes[cell] = new PlotCube(Furniture(Constant.InteriorPortalCubeId), 900) {
            Position = cell,
            Type = PlotCube.CubeType.Default,
            Interact = new InteractCube(cell, new FunctionCubeMetadata(Constant.InteriorPortalCubeId, 0, ConfigurableCubeType.UGCPortal,
                InteractCubeState.Available, InteractCubeControlType.None, [], 0, null)),
        };
        session.Field!.SpawnCubePortal(plot.Cubes[cell]);
        Stock(First, 1);

        Apply(1);

        Assert.That(plot.Cubes, Has.Count.EqualTo(2));
        Assert.That(session.Field.GetPortals().Select(portal => portal.ObjectId),
            Is.EqualTo(new[] { plot.Cubes[cell].Interact!.PortalSettings!.PortalObjectId }));
    }

    // A setting of a notice or a portal changed while the plot is being saved stays, on the cube and in its row: the
    // save writes the settings of its copy over the row, so the changed ones are written again after it.
    [TestCase("text")]
    [TestCase("distance")]
    [TestCase("name")]
    [TestCase("method")]
    [TestCase("destination")]
    [TestCase("target")]
    public void ASettingChangedDuringTheSave_Stays(string setting) {
        const int noticeId = 50420005;
        bool notice = setting is "text" or "distance";
        var function = new FunctionCubeMetadata(noticeId, 0, notice ? ConfigurableCubeType.UGCNotice : ConfigurableCubeType.UGCPortal, InteractCubeState.Available,
            InteractCubeControlType.None, [], 0, null);
        ItemMetadata speaker = Furniture(noticeId) with { Install = new ItemMetadataInstall(true, 0, noticeId, false, MapAttribute.none) };
        test.Register(speaker);
        var functions = (IDictionary<int, FunctionCubeMetadata>) typeof(FunctionCubeMetadataStorage)
            .GetField("FunctionCubeMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.FunctionCubeMetadata)!;
        functions[noticeId] = function;
        typeof(GameStorage).GetField("functionCubeMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Storage, session.FunctionCubeMetadata);
        Stock(noticeId, 1);
        var cell = new Vector3B(-5, -5, 1);
        Assert.That(session.Housing.TryPlaceCube(new PlotCube(speaker, session.Item.Furnishing.GetItem(noticeId)!.Uid) { Type = PlotCube.CubeType.Default },
            plot, speaker, cell, 0, out PlotCube? placed), Is.True);
        void Change() {
            InteractCube interact = plot.Cubes[cell].Interact!;
            switch (setting) {
                case "text": interact.NoticeSettings!.Notice = "new"; break;
                case "distance": interact.NoticeSettings!.Distance = 7; break;
                case "name": interact.PortalSettings!.PortalName = "new"; break;
                case "method": interact.PortalSettings!.Method = PortalActionType.Touch; break;
                case "destination": interact.PortalSettings!.Destination = CubePortalDestination.FriendHome; break;
                case "target": interact.PortalSettings!.DestinationTarget = "new"; break;
            }
        }
        string Stored() {
            using var context = new Ms2Context(test.Options);
            var interact = context.UgcMapCube.Single(row => row.ItemId == noticeId).Interact;
            return $"{interact?.NoticeSettings} {interact?.PortalSettings}";
        }
        string before = Stored();
        void Save(Action? during) {
            test.FailSave = _ => {
                during?.Invoke();
                return false;
            };
            typeof(FieldManager).GetMethod("CommitPlot", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session.Field, [session]);
            test.FailSave = null;
        }

        Save(Change);

        Assert.That(plot.Cubes[cell], Is.Not.SameAs(placed), "the saved cube is in its place");
        string after = Stored();
        Assert.That(after, Is.Not.EqualTo(before));

        Save(null);
        Assert.That(Stored(), Is.EqualTo(after), "the cube has what its row has");
    }

    // The notice cubes of a layout keep their text and distance, stored with the cubes, and each its own copy. The
    // players in the home get them with the place; the packet that replaces a floor cube has no notice, so the notice's own
    // packet follows it. One by one: the cubes placed one at a time, after a refused store of all or in the planner.
    [Test]
    public void Apply_CopiesTheNoticeSettings([Values] bool oneByOne, [Values(0, 1)] int z) {
        const int noticeId = 50420004;
        var function = new FunctionCubeMetadata(noticeId, 0, ConfigurableCubeType.UGCNotice, InteractCubeState.Available,
            InteractCubeControlType.None, [], 0, null);
        ItemMetadata speaker = Furniture(noticeId) with { Install = new ItemMetadataInstall(true, 0, noticeId, false, MapAttribute.none) };
        test.Register(speaker);
        var functions = (IDictionary<int, FunctionCubeMetadata>) typeof(FunctionCubeMetadataStorage)
            .GetField("FunctionCubeMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.FunctionCubeMetadata)!;
        functions[noticeId] = function;
        typeof(GameStorage).GetField("functionCubeMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Storage, session.FunctionCubeMetadata);
        Stock(noticeId, 1);
        Stock(First, 1);
        HomeLayout layout = Layout(1);
        var cell = new Vector3B(-5, -5, z);
        var source = new PlotCube(speaker, 0) { Position = cell, Type = PlotCube.CubeType.Default, Interact = new InteractCube(cell, function) };
        source.Interact.NoticeSettings = new CubeNoticeSettings { Notice = "hey", Distance = 3 };
        layout.Cubes.Add(source);
        session.Field!.Players[session.Player.ObjectId] = session.Player;
        test.TakeSent();
        if (oneByOne) {
            RefuseTogether(EntityState.Added);
        }

        session.Housing.ApplyLayout(plot, layout, isBlueprint: true);

        test.FailSave = null;
        PlotCube cube = plot.Cubes[cell];
        CubeNoticeSettings placed = cube.Interact!.NoticeSettings!;
        string place = Convert.ToHexString((z == 0
            ? CubePacket.ReplaceCube(session.Player.ObjectId, cube)
            : CubePacket.PlaceCube(session.Player.ObjectId, plot, cube)).ToArray());
        string notice = Convert.ToHexString(HomeActionPacket.SendCubeNoticeSettings(cube).ToArray());
        List<string> sent = test.TakeSent().Select(Convert.ToHexString).ToList();
        Assert.Multiple(() => {
            Assert.That((placed.Notice, placed.Distance), Is.EqualTo(("hey", (byte) 3)));
            Assert.That(sent.Count(packet => packet == place), Is.EqualTo(1), "the place");
            Assert.That(sent.Count(packet => packet == notice), Is.EqualTo(z == 0 ? 1 : 0), "the notice's own packet");
            Assert.That(sent.IndexOf(notice), z == 0 ? Is.GreaterThan(sent.IndexOf(place)) : Is.EqualTo(-1));
            Assert.That(z == 0 || place.EndsWith("01" + "0300" + "680065007900" + "03"), Is.True, "the place has the notice");
        });
        // Stored with the place in both cases: no save of the plot has run.
        using var context = new Ms2Context(test.Options);
        var stored = context.UgcMapCube.Single(row => row.ItemId == noticeId).Interact?.NoticeSettings;
        Assert.That((stored?.Notice, stored?.Distance), Is.EqualTo(("hey", (byte?) 3)));

        placed.Notice = "changed";
        Assert.That(source.Interact.NoticeSettings.Notice, Is.EqualTo("hey"));
    }
}
