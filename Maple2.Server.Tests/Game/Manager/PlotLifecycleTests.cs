using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Caching;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using StoredItem = Maple2.Model.Game.Item;

namespace Maple2.Server.Tests.Game.Manager;

// The owner's outdoor plot through its life, on a real plot row, a field the game server finds, and the World plot
// updates: a buy takes its cost once, writes the owner and the expiry and tells the other channels, and a second buy
// of any plot is refused; an extension takes its cost once and moves the expiry by the extension's days, and cannot
// be repeated while more than thirty days are left; a forfeit frees the row, gives nothing and tells the other
// channels, and a second forfeit finds nothing to give up. The map, plot and costs are made up.
public class PlotLifecycleTests {
    private const int MapId = 2000902, PlotNumber = 7, Meso = 90000001;
    private const int ContractCost = 1000, ExtensionCost = 400;
    private static readonly TimeSpan ContractDays = TimeSpan.FromDays(30);

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private long rowId;

    private void Start(long owner = 0, TimeSpan? expiresIn = null) {
        test = new TestGameSession();
        test.Start();
        session.Housing.InitNewHome("home", null);
        var metadata = new UgcMapGroup(PlotNumber, 0, 0, new UgcMapGroup.Cost(ContractCost, Meso, 30), new UgcMapGroup.Cost(ExtensionCost, Meso, 30),
            new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0));
        var ugcMaps = (LRUCache<int, UgcMapMetadata>) typeof(MapMetadataStorage)
            .GetField("UgcCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(test.MapMetadata)!;
        ugcMaps.AddReplace(MapId, new UgcMapMetadata(MapId, new Dictionary<int, UgcMapGroup> { [PlotNumber] = metadata }));
        using (var context = new Ms2Context(test.Options)) {
            var model = new Maple2.Database.Model.UgcMap {
                MapId = MapId, Number = PlotNumber, Indoor = false,
                OwnerId = owner == 0 ? 0 : session.AccountId,
                ExpiryTime = owner == 0 ? default : DateTimeOffset.UtcNow + (expiresIn ?? TimeSpan.FromDays(10)),
            };
            context.UgcMap.Add(model);
            context.SaveChanges();
            rowId = model.Id;
        }
        test.EnterMap(TestGameSession.Map(MapId));
        test.ServeField();
        var plot = new Plot(metadata) { Id = rowId, MapId = MapId, Number = PlotNumber };
        if (owner != 0) {
            plot.OwnerId = session.AccountId;
            plot.ExpiryTime = (DateTimeOffset.UtcNow + (expiresIn ?? TimeSpan.FromDays(10))).ToUnixTimeSeconds();
            session.Housing.SetPlot(plot);
        }
        session.Field!.Plots[PlotNumber] = plot;
        session.Currency.Meso = 5000;
        test.TakeSent();
    }

    private Maple2.Database.Model.UgcMap Row() {
        using var context = new Ms2Context(test.Options);
        return context.UgcMap.AsEnumerable().Single(row => row.Id == rowId);
    }

    private string[] Sent() => test.TakeSent().Select(Convert.ToHexString).ToArray();
    private static string Error(UgcMapError error) => Convert.ToHexString(CubePacket.Error(error).ToArray());

    [Test]
    public void Buy_TakesTheCostOnce_StoresTheOwner_AndTellsTheOtherChannels() {
        Start();

        Assert.That(session.Housing.BuyPlot(PlotNumber), Is.True);

        Assert.That(session.Currency.Meso, Is.EqualTo(5000 - ContractCost));
        Maple2.Database.Model.UgcMap row = Row();
        Assert.That(row.OwnerId, Is.EqualTo(session.AccountId));
        Assert.That(row.ExpiryTime, Is.GreaterThan(DateTimeOffset.UtcNow + ContractDays - TimeSpan.FromMinutes(5)));
        Assert.That(session.Player.Value.Home.Outdoor?.Number, Is.EqualTo(PlotNumber));
        FieldPlotRequest update = test.World.PlotUpdates.Single();
        Assert.That((update.MapId, update.PlotNumber), Is.EqualTo((MapId, PlotNumber)));
        Assert.That(update.UpdatePlot.Forfeit, Is.False);
    }

    // The World server does not answer: the plot is stored and paid by then, so the purchase goes on to its end.
    // A failure here must not cost the owner the confirmation and the home.
    [Test]
    public void Buy_WhileTheWorldIsDown_IsConfirmed() {
        Start();
        test.World.PlotUpdateError = new RpcException(new Status(StatusCode.Unavailable, "down"));

        Assert.That(session.Housing.BuyPlot(PlotNumber), Is.True);

        Assert.That(Row().OwnerId, Is.EqualTo(session.AccountId));
        Assert.That(session.Player.Value.Home.Outdoor?.Number, Is.EqualTo(PlotNumber));
        Assert.That(test.World.PlotUpdates, Has.Count.EqualTo(1));
    }

    [Test]
    public void Forfeit_WhileTheWorldIsDown_IsDone() {
        Start(owner: 1);
        test.World.PlotUpdateError = new RpcException(new Status(StatusCode.Unavailable, "down"));

        Assert.That(session.Housing.ForfeitPlot(), Is.Not.Null);

        Assert.That(Row().OwnerId, Is.EqualTo(0));
        Assert.That(session.Player.Value.Home.Outdoor, Is.Null);
    }

    [Test]
    public void Buy_AgainIsRefused_AndTakesNothing() {
        Start();
        session.Housing.BuyPlot(PlotNumber);
        test.TakeSent();

        Assert.That(session.Housing.BuyPlot(PlotNumber), Is.False);

        Assert.That(Sent(), Is.EqualTo(new[] { Error(UgcMapError.s_ugcmap_my_house) }));
        Assert.That(session.Currency.Meso, Is.EqualTo(5000 - ContractCost));
        Assert.That(test.World.PlotUpdates, Has.Count.EqualTo(1));
    }

    [Test]
    public void Extend_TakesTheCostOnce_AndMovesTheExpiry() {
        Start(owner: 1, expiresIn: TimeSpan.FromDays(10));
        DateTimeOffset before = Row().ExpiryTime;

        session.Housing.ExtendPlot();

        Assert.That(session.Currency.Meso, Is.EqualTo(5000 - ExtensionCost));
        Assert.That(Row().ExpiryTime - before, Is.EqualTo(TimeSpan.FromDays(30)).Within(TimeSpan.FromSeconds(1)));
        Assert.That(test.World.PlotUpdates.Single().UpdatePlot.Forfeit, Is.False);
    }

    [Test]
    public void Extend_AgainWithMoreThanThirtyDaysLeft_IsRefusedAndTakesNothing() {
        Start(owner: 1, expiresIn: TimeSpan.FromDays(10));
        session.Housing.ExtendPlot();
        test.TakeSent();
        DateTimeOffset after = Row().ExpiryTime;

        session.Housing.ExtendPlot();

        Assert.That(Sent(), Is.EqualTo(new[] { Error(UgcMapError.s_ugcmap_not_extension_date) }));
        Assert.That(session.Currency.Meso, Is.EqualTo(5000 - ExtensionCost));
        Assert.That(Row().ExpiryTime, Is.EqualTo(after));
    }

    // The owner extends from any map (the home, a town). The plot's own field gets the new expiry, not the field the
    // owner stands in, and the owner is told it worked. The charge was stored and then answered with a system error,
    // with the old expiry kept in the session, so a second try was charged again.
    [Test]
    public void Extend_FromAnotherMap_IsChargedOnce_AndReachesThePlotsMap() {
        Start(owner: 1, expiresIn: TimeSpan.FromDays(10));
        FieldManager plotField = session.Field!;
        test.EnterMap(TestGameSession.Map(2000001));

        session.Housing.ExtendPlot();
        plotField.RunFieldActions();

        long expiry = Row().ExpiryTime.ToUnixTimeSeconds();
        FieldPlotRequest update = test.World.PlotUpdates.Single();
        string[] sent = Sent();
        Assert.Multiple(() => {
            Assert.That(sent, Does.Contain(Convert.ToHexString(CubePacket.ExtendPlot().ToArray())));
            Assert.That(sent, Does.Not.Contain(Error(UgcMapError.s_ugcmap_system_error)));
            Assert.That(session.Player.Value.Home.Outdoor!.ExpiryTime, Is.EqualTo(expiry));
            Assert.That(plotField.Plots[PlotNumber].ExpiryTime, Is.EqualTo(expiry));
            Assert.That((update.MapId, update.PlotNumber), Is.EqualTo((MapId, PlotNumber)));
        });

        session.Housing.ExtendPlot();
        Assert.That(session.Currency.Meso, Is.EqualTo(5000 - ExtensionCost));
    }

    // A home name set away from the plot goes to the plot's map too: the other channels were told of the plot's number
    // on the map the owner stood in.
    [Test]
    public void Name_FromAnotherMap_ReachesThePlotsMap() {
        Start(owner: 1);
        FieldManager plotField = session.Field!;
        test.EnterMap(TestGameSession.Map(2000001));

        session.Housing.SetName("new name");
        plotField.RunFieldActions();

        FieldPlotRequest update = test.World.PlotUpdates.Single();
        Assert.That((update.MapId, update.PlotNumber), Is.EqualTo((MapId, PlotNumber)));
        Assert.That(plotField.Plots[PlotNumber].Name, Is.EqualTo("new name"));
    }

    [Test]
    public void Forfeit_FreesTheRow_GivesNothing_AndTellsTheOtherChannels() {
        Start(owner: 1);

        PlotInfo? plot = session.Housing.ForfeitPlot();

        Assert.That(plot, Is.Not.Null);
        Assert.That(Row().OwnerId, Is.EqualTo(0));
        Assert.That(session.Currency.Meso, Is.EqualTo(5000));
        Assert.That(session.Player.Value.Home.Outdoor, Is.Null);
        FieldPlotRequest update = test.World.PlotUpdates.Single();
        Assert.That((update.MapId, update.PlotNumber, update.UpdatePlot.AccountId, update.UpdatePlot.Forfeit),
            Is.EqualTo((MapId, PlotNumber, session.AccountId, true)));
    }

    private const int Table = 50420002, MaidItem = 50420003;

    // A cube row on the plot, and the cube on the field's plot.
    private PlotCube Place(int itemId, byte x) {
        session.ItemMetadata.TryGet(itemId, out ItemMetadata? metadata);
        Plot plot = session.Field!.Plots[PlotNumber];
        using GameStorage.Request db = test.Storage.Context();
        PlotCube cube = db.CreateCube(plot, new PlotCube(metadata!) { Position = new Vector3B(x, 1, 0), Type = PlotCube.CubeType.Construction })!;
        plot.Cubes[cube.Position] = cube;
        plot.MarkCubesChanged();
        return cube;
    }

    private void StartWithFurnishings(int slotMax = 100) {
        Start(owner: 1);
        FieldManager field = session.Field!;
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        test.Register(TestGameSession.Metadata(Table, slotMax: slotMax));
        test.Register(TestGameSession.Metadata(MaidItem, slotMax: 1) with { Housing = new ItemMetadataHousing(0, 0, 0, default, true, 3) });
    }

    private bool RowHasCubes() {
        using GameStorage.Request db = test.Storage.Context();
        return db.HasCubes(rowId);
    }

    private int StoredAmount(int itemId) {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetItemGroups(session.AccountId, ItemGroup.Furnishing).TryGetValue(ItemGroup.Furnishing, out List<StoredItem>? rows)
            ? rows.Where(row => row.Id == itemId).Sum(row => row.Amount) : 0;
    }

    // "The outdoor materials will be returned" (s_realestate_sell_desc of the client's contract window).
    [Test]
    public void Forfeit_GivesTheFurnishingsBack() {
        StartWithFurnishings();
        Assert.That(session.Item.Furnishing.AddCube(Table), Is.Not.Zero); // one in storage already
        Place(Table, 1);
        Place(Table, 2);
        PlotCube maid = Place(MaidItem, 3);
        using (GameStorage.Request db = test.Storage.Context()) {
            db.CreateMaid(new Maid { Uid = maid.Id, OwnerId = session.AccountId, ItemId = MaidItem, MaidId = 3, CreationTime = 1700000000, ExpiryTime = 1702592000 });
        }
        test.TakeSent();

        Assert.That(session.Housing.ForfeitPlot(), Is.Not.Null);

        StoredItem? maidItem = session.Item.Furnishing.GetItem(MaidItem);
        using GameStorage.Request check = test.Storage.Context();
        Assert.Multiple(() => {
            Assert.That((Row().OwnerId, RowHasCubes()), Is.EqualTo((0L, false)));
            Assert.That((session.Item.Furnishing.GetItem(Table)?.Amount, StoredAmount(Table)), Is.EqualTo(((int?) 3, 3)));
            Assert.That(maidItem?.Amount, Is.EqualTo(1));
            Assert.That(maidItem == null ? null : check.GetMaid(maidItem.Uid)?.MaidId, Is.EqualTo(3));
            Assert.That(check.GetAllMail(session.CharacterId), Is.Empty);
            string[] sent = Sent();
            Assert.That(sent, Does.Contain(Convert.ToHexString(CubePacket.BulkBuild(true).ToArray())));
            Assert.That(sent, Does.Contain(Convert.ToHexString(CubePacket.BulkBuild(false).ToArray())));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    [Test]
    public void Forfeit_MailsTheFurnishingsStorageDoesNotTake() {
        StartWithFurnishings(slotMax: 1);
        session.Item.Furnishing.AddCube(Table);
        Place(Table, 1);

        Assert.That(session.Housing.ForfeitPlot(), Is.Not.Null);

        using GameStorage.Request check = test.Storage.Context();
        Assert.That(check.GetAllMail(session.CharacterId).SelectMany(mail => mail.Items).Select(item => (item.Id, item.Amount)), Is.EqualTo(new[] { (Table, 1) }));
        Assert.That((session.Item.Furnishing.GetItem(Table)?.Amount, RowHasCubes()), Is.EqualTo(((int?) 1, false)));
    }

    [Test]
    public void Forfeit_NotStored_KeepsThePlotAndItsFurnishings() {
        StartWithFurnishings();
        PlotCube cube = Place(Table, 1);
        test.TakeSent();
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.UgcMapCube>()
            .Any(entry => entry.State == Microsoft.EntityFrameworkCore.EntityState.Deleted);

        Assert.That(session.Housing.ForfeitPlot(), Is.Null);
        test.FailSave = null;

        Assert.That((Row().OwnerId, RowHasCubes(), StoredAmount(Table)), Is.EqualTo((session.AccountId, true, 0)));
        Assert.That(session.Item.Furnishing.GetItem(Table)?.Amount ?? 0, Is.EqualTo(0));
        Assert.That(session.Player.Value.Home.Outdoor, Is.Not.Null);
        Assert.That(session.Field!.Plots[PlotNumber].Cubes, Does.ContainKey(cube.Position));
        Assert.That(Sent(), Does.Contain(Error(UgcMapError.s_ugcmap_db)));
    }

    // The plot's cubes went back to their owner: they leave the plot, or its next owner would have them.
    [Test]
    public void Forfeit_TakesTheCubesOffThePlot() {
        Start(owner: 1);
        FieldManager field = session.Field!;
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        Plot plot = field.Plots[PlotNumber];
        var cube = new PlotCube(TestGameSession.Metadata(50420001), 900) { Position = new Vector3B(1, 2, 3), Type = PlotCube.CubeType.Construction };
        plot.Cubes[cube.Position] = cube;
        plot.MarkCubesChanged();

        Assert.That(session.Housing.ForfeitPlot(), Is.Not.Null);

        Assert.That(field.Plots[PlotNumber], Is.SameAs(plot));
        Assert.That(plot.Cubes, Is.Empty);
        Assert.That(plot.WalkSpace.Cubes, Is.Empty);
        Assert.That(Sent(), Does.Contain(Convert.ToHexString(CubePacket.RemoveCube(field.FieldActor.ObjectId, cube.Position).ToArray())));
    }

    // Given up from another map, the plot changes on the thread of its own field.
    [Test]
    public void Forfeit_FromAnotherMap_FreesThePlotOnItsFieldsThread() {
        (FieldManager plotField, Plot plot) = ForfeitFromAnotherMap();
        Assert.That((plot.OwnerId, plot.Cubes.Count), Is.EqualTo((session.AccountId, 1)));
        Assert.That((Row().OwnerId, session.Player.Value.Home.Outdoor), Is.EqualTo((0L, (PlotInfo?) null)));

        plotField.RunFieldActions();

        Assert.That((plot.OwnerId, plot.Name, plot.Cubes.Count), Is.EqualTo((0L, "", 0)));
    }

    // Bought and read again before the field came to it: the new owner's plot stays as it is.
    [Test]
    public void Forfeit_FromAnotherMap_LeavesThePlotOfTheNextOwner() {
        (FieldManager plotField, Plot plot) = ForfeitFromAnotherMap();
        (plot.OwnerId, plot.Name) = (session.AccountId + 1, "next");

        plotField.RunFieldActions();

        Assert.That((plot.OwnerId, plot.Name, plot.Cubes.Count), Is.EqualTo((session.AccountId + 1, "next", 1)));
    }

    private (FieldManager Field, Plot Plot) ForfeitFromAnotherMap() {
        Start(owner: 1);
        FieldManager plotField = session.Field!;
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(plotField, new FieldActor(plotField, 99, plotField.Metadata, null!));
        Plot plot = plotField.Plots[PlotNumber];
        plot.Name = "old";
        var cube = new PlotCube(TestGameSession.Metadata(50420001), 900) { Position = new Vector3B(1, 2, 3), Type = PlotCube.CubeType.Construction };
        plot.Cubes[cube.Position] = cube;
        plot.MarkCubesChanged();
        test.EnterMap(TestGameSession.Map(2000001));

        Assert.That(session.Housing.ForfeitPlot(), Is.Not.Null);
        return (plotField, plot);
    }

    [Test]
    public void Forfeit_Twice_FindsNothingToGiveUp() {
        Start(owner: 1);
        session.Housing.ForfeitPlot();
        test.TakeSent();

        Assert.That(session.Housing.ForfeitPlot(), Is.Null);

        Assert.That(Sent(), Is.EqualTo(new[] { Error(UgcMapError.s_ugcmap_dont_have_ownership) }));
        Assert.That(test.World.PlotUpdates, Has.Count.EqualTo(1));
    }
}
