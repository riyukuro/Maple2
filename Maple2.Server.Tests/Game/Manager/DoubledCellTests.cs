using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Caching;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Scheduler;
using UgcMapCube = Maple2.Database.Model.UgcMapCube;

namespace Maple2.Server.Tests.Game.Manager;

// Two cube rows on one cell of a plot, as two instances of a home could write: the plot loads with the oldest cube
// there, the other one's row stays until its owner has it back in storage, and no place makes such a pair. The map,
// plot, template and item ids are made up.
public class DoubledCellTests {
    private const int Kept = 50430001, Second = 50430002, Unknown = 50430003, Price = 10, OutdoorMap = 2000903, OutdoorNumber = 5;
    private static readonly Vector3B Cell = new(-1, -1, 0), Beside = new(-2, -1, 0);

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private ItemMetadata kept = null!, second = null!;
    private Plot plot = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        test.SetTable(new FurnishingShopTable(new Dictionary<int, FurnishingShopTable.Entry> {
            [Kept] = new(Kept, true, FurnishingCurrencyType.Meso, Price),
            [Second] = new(Second, true, FurnishingCurrencyType.Meso, Price),
        }));
        kept = Furniture(Kept);
        second = Furniture(Second);
        test.Register(kept, second);
        test.Start();
        session.Player.Value.Home.SetArea(10);
        session.Player.Value.Home.SetHeight(4);
        session.Currency.Meso = 1000;
        plot = test.EnterHome();
        plot.Id = session.Player.Value.Home.Indoor.Id;
        session.Field!.Players.Clear();
        typeof(GameSession).GetField("<SeatRelease>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, new SeatReleaseEcho());
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() => test.FailSave = null;

    private static ItemMetadata Furniture(int id) => TestGameSession.Metadata(id, slotMax: 5) with {
        Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false),
        Install = new ItemMetadataInstall(true, 0, 0, false, MapAttribute.none),
    };

    private PlotCube Place(ItemMetadata metadata, Vector3B position) {
        var cube = new PlotCube(metadata, session.Item.Furnishing.AddCube(metadata.Id)) { Type = PlotCube.CubeType.Default };
        Assert.That(session.Housing.TryPlaceCube(cube, plot, metadata, position, 0, out PlotCube? placed), Is.True);
        return placed!;
    }

    private void MoveRow(long id, Vector3B position) {
        using var context = new Ms2Context(test.Options);
        UgcMapCube row = context.UgcMapCube.Single(cube => cube.Id == id);
        (row.X, row.Y, row.Z) = (position.X, position.Y, position.Z);
        context.SaveChanges();
    }

    // The home as another load finds it, with the row of the second cube on the first one's cell.
    private (PlotCube First, PlotCube Second, HomeFieldManager Home) LoadDoubled() {
        PlotCube first = Place(kept, Cell), other = Place(second, Beside);
        MoveRow(other.Id, Cell);
        var home = (HomeFieldManager) session.Field!;
        home.Plots.Clear();
        home.LoadPlots();
        plot = home.Plots[session.Player.Value.Home.Indoor.Number];
        test.TakeSent();
        return (first, other, home);
    }

    private long[] Rows(long? plotId = null) {
        long id = plotId ?? plot.Id;
        using var context = new Ms2Context(test.Options);
        return context.UgcMapCube.Where(row => row.UgcMapId == id).Select(row => row.Id).OrderBy(row => row).ToArray();
    }

    // Another instance of the plot builds on the cell.
    private long BuiltElsewhere(int itemId, Vector3B position) {
        using var context = new Ms2Context(test.Options);
        var row = new UgcMapCube { UgcMapId = plot.Id, ItemId = itemId, X = position.X, Y = position.Y, Z = position.Z };
        context.UgcMapCube.Add(row);
        context.SaveChanges();
        return row.Id;
    }

    private static void Commit(FieldManager field, GameSession session) =>
        typeof(FieldManager).GetMethod("CommitPlot", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(field, [session]);

    private bool Outdated(HomeFieldManager home) {
        using GameStorage.Request db = test.Storage.Context();
        return home.Outdated(db);
    }

    private int Held(int itemId) => session.Item.Furnishing.GetItem(itemId)?.Amount ?? 0;

    private int Stored(int itemId) {
        using var context = new Ms2Context(test.Options);
        return context.Item.Where(row => row.ItemId == itemId).Sum(row => row.Amount);
    }

    // What GameSession.EnterField reads besides the home.
    private void ReadyToEnter(FieldManager field) {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.SetTable(new InsigniaTable(new Dictionary<int, InsigniaTable.Entry>()));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>>(), new Dictionary<int, long>()));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry>()));
        test.SetTable(new PrestigeLevelAbilityTable(new Dictionary<int, PrestigeLevelAbilityMetadata>()));
        test.SetTable(new CharacterAbilityTable(new Dictionary<int, CharacterAbilityTable.Entry>()));
        test.SetTable(new PaybackTable([]));
        test.SetTable(new GuildTable(
            new Dictionary<int, IReadOnlyDictionary<short, GuildTable.Buff>>(),
            new Dictionary<int, IReadOnlyDictionary<int, GuildTable.House>>(),
            new Dictionary<GuildNpcType, IReadOnlyDictionary<short, GuildTable.Npc>>(),
            new Dictionary<short, GuildTable.Property>()));
        test.SavingConfig(session);
        session.Survival = new SurvivalManager(session);
        session.Ride = new RideManager(session);
        typeof(GuildManager).GetField("session", any)!.SetValue(session.Guild, session);
        typeof(GameSession).GetField(nameof(GameSession.Scheduler))!.SetValue(session, new EventQueue(Serilog.Log.Logger));
        FieldEntryTests.Complete(field);
        typeof(Actor<Player>).GetField("<Field>k__BackingField", any)!.SetValue(session.Player, field);
        test.TakeSent();
    }

    private string[] Sent() => test.TakeSent().Select(Convert.ToHexString).ToArray();

    [Test]
    public void Load_KeepsTheOldestCube() {
        (PlotCube first, PlotCube _, HomeFieldManager _) = LoadDoubled();

        Assert.Multiple(() => {
            Assert.That(plot.Cubes.Keys, Is.EqualTo(new[] { Cell }));
            Assert.That(plot.Cubes[Cell].Id, Is.EqualTo(first.Id));
            Assert.That(plot.Cubes[Cell].ItemId, Is.EqualTo(Kept));
        });
    }

    [Test]
    public void Save_LeavesTheOtherRow_AndTheHomeStaysCurrent() {
        (PlotCube first, PlotCube other, HomeFieldManager home) = LoadDoubled();
        Assert.That(Outdated(home), Is.False);

        Commit(home, session);

        Assert.Multiple(() => {
            Assert.That(Rows(), Is.EqualTo(new[] { first.Id, other.Id }));
            Assert.That(Outdated(home), Is.False);
        });
    }

    [Test]
    public void OutdoorPlot_LoadsToo_AndItsSaveLeavesTheOtherRows() {
        var group = new UgcMapGroup(OutdoorNumber, 0, 0, new UgcMapGroup.Cost(0, 0, 0), new UgcMapGroup.Cost(0, 0, 0), new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0));
        var maps = (LRUCache<int, UgcMapMetadata>) typeof(MapMetadataStorage)
            .GetField("UgcCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(test.MapMetadata)!;
        maps.AddReplace(OutdoorMap, new UgcMapMetadata(OutdoorMap, new Dictionary<int, UgcMapGroup> { [OutdoorNumber] = group }));
        long id;
        using (var context = new Ms2Context(test.Options)) {
            var row = new Maple2.Database.Model.UgcMap {
                MapId = OutdoorMap, Number = OutdoorNumber, OwnerId = session.AccountId, ExpiryTime = DateTimeOffset.UtcNow + TimeSpan.FromDays(10),
            };
            context.UgcMap.Add(row);
            context.SaveChanges();
            id = row.Id;
            context.UgcMapCube.Add(new UgcMapCube { UgcMapId = id, ItemId = Kept, X = -1, Y = -1 });
            context.SaveChanges();
            context.UgcMapCube.Add(new UgcMapCube { UgcMapId = id, ItemId = Second, X = -1, Y = -1 });
            context.SaveChanges();
            context.UgcMapCube.Add(new UgcMapCube { UgcMapId = id, ItemId = Unknown, X = -2, Y = -1 });
            context.SaveChanges();
        }
        test.EnterMap(TestGameSession.Map(OutdoorMap));
        using (GameStorage.Request db = test.Storage.Context()) {
            plot = db.LoadPlotsForMap(OutdoorMap).Single();
        }
        session.Field!.Plots[OutdoorNumber] = plot;
        session.Housing.SetPlot(plot);
        long[] before = Rows();

        Commit(session.Field, session);

        Assert.Multiple(() => {
            Assert.That(before, Has.Length.EqualTo(3));
            Assert.That(plot.Cubes[Cell].ItemId, Is.EqualTo(Kept));
            Assert.That(Rows(), Is.EqualTo(before));
        });
    }

    // A cube whose item the data does not have: no save deletes its row, the home is still saved, and the cell can be
    // built on.
    [Test]
    public void Home_WithACubeOfAnUnknownItem_IsSaved_AndKeepsTheRow() {
        PlotCube first = Place(kept, Cell);
        long unknown = BuiltElsewhere(Unknown, Beside);
        var home = (HomeFieldManager) session.Field!;
        home.Plots.Clear();
        home.LoadPlots();
        plot = home.Plots[session.Player.Value.Home.Indoor.Number];
        bool outdated = Outdated(home);
        plot.Cubes[Cell].Rotation = 90;
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SetCubeRotation(first.Id, 90), Is.True);
        }

        Commit(home, session);
        PlotCube onIt = Place(second, Beside);

        Assert.Multiple(() => {
            Assert.That(outdated, Is.False);
            Assert.That(plot.Cubes.Keys, Is.EquivalentTo(new[] { Cell, Beside }));
            Assert.That(Rows(), Is.EqualTo(new[] { first.Id, unknown, onIt.Id }.Order()));
            Assert.That(Outdated(home), Is.False);
        });
    }

    // A save that replaces every cube (a model house) leaves that row too.
    [Test]
    public void ReplacingEveryCube_KeepsTheRowOfAnUnknownItem() {
        Place(kept, Cell);
        long unknown = BuiltElsewhere(Unknown, Beside);

        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SaveCubes(plot, [], session.CharacterId), Is.Not.Null);
        }

        Assert.That(Rows(), Is.EqualTo(new[] { unknown }));
    }

    [Test]
    public void Entry_GivesTheOtherCubeBack_Once() {
        (PlotCube first, PlotCube _, HomeFieldManager home) = LoadDoubled();
        ReadyToEnter(home);

        Assert.That(session.EnterField(), Is.True);
        session.Housing.ReturnLeftOut();

        Assert.Multiple(() => {
            Assert.That(Rows(), Is.EqualTo(new[] { first.Id }));
            Assert.That((Held(Second), Stored(Second)), Is.EqualTo((1, 1)));
            Assert.That((Held(Kept), Stored(Kept)), Is.EqualTo((0, 0)));
            Assert.That(plot.Cubes[Cell].Id, Is.EqualTo(first.Id));
            Assert.That(Outdated(home), Is.False);
        });
    }

    [Test]
    public void StorageFull_KeepsTheRow_UntilThereIsRoom() {
        (PlotCube first, PlotCube other, HomeFieldManager home) = LoadDoubled();
        long stack = 0;
        for (int i = 0; i < 5; i++) {
            stack = session.Item.Furnishing.AddCube(Second);
        }

        session.Housing.ReturnLeftOut();
        long[] whileFull = Rows();
        int heldWhileFull = Held(Second);
        session.Item.Furnishing.RemoveItem(stack);
        session.Housing.ReturnLeftOut();

        Assert.Multiple(() => {
            Assert.That(whileFull, Is.EqualTo(new[] { first.Id, other.Id }));
            Assert.That(heldWhileFull, Is.EqualTo(5));
            Assert.That(Rows(), Is.EqualTo(new[] { first.Id }));
            Assert.That(Held(Second), Is.EqualTo(1));
            Assert.That(Outdated(home), Is.False);
        });
    }

    [Test]
    public void ReturnNotStored_KeepsTheRow_ForTheNextEntry() {
        (PlotCube first, PlotCube other, HomeFieldManager _) = LoadDoubled();
        test.FailSave = _ => true;
        session.Housing.ReturnLeftOut();
        test.FailSave = null;
        (long[] Rows, int Held) refused = (Rows(), Held(Second));

        session.Housing.ReturnLeftOut();

        Assert.Multiple(() => {
            Assert.That(refused.Rows, Is.EqualTo(new[] { first.Id, other.Id }));
            Assert.That(refused.Held, Is.Zero);
            Assert.That(Rows(), Is.EqualTo(new[] { first.Id }));
            Assert.That((Held(Second), Stored(Second)), Is.EqualTo((1, 1)));
        });
    }

    [Test]
    public void GivenBackElsewhere_IsNotGivenAgain() {
        (PlotCube first, PlotCube other, HomeFieldManager _) = LoadDoubled();
        using (var context = new Ms2Context(test.Options)) {
            context.UgcMapCube.Remove(context.UgcMapCube.Single(row => row.Id == other.Id));
            context.SaveChanges();
        }

        session.Housing.ReturnLeftOut();

        Assert.Multiple(() => {
            Assert.That(Rows(), Is.EqualTo(new[] { first.Id }));
            Assert.That(Held(Second), Is.Zero);
        });
    }

    // From storage and bought: the answer is the one for a taken cell, and the player keeps the cube or the price.
    [TestCase(true)]
    [TestCase(false)]
    public void Place_OnACellBuiltElsewhere_IsRefused_AndTakesNothing(bool fromStorage) {
        long elsewhere = BuiltElsewhere(Kept, Cell);
        long uid = fromStorage ? session.Item.Furnishing.AddCube(Second) : 0;
        test.TakeSent();

        bool placed = session.Housing.TryPlaceCube(new PlotCube(second, uid) { Type = PlotCube.CubeType.Default }, plot, second, Cell, 0, out _);

        string error = Convert.ToHexString(CubePacket.EditError(CubePacket.Edit.Place, UgcMapError.s_ugcmap_create_on_non_empty_area, session.Player.ObjectId).ToArray());
        Assert.Multiple(() => {
            Assert.That(placed, Is.False);
            Assert.That(Sent(), Does.Contain(error));
            Assert.That(Rows(), Is.EqualTo(new[] { elsewhere }));
            Assert.That(plot.Cubes, Is.Empty);
            Assert.That(Held(Second), Is.EqualTo(fromStorage ? 1 : 0));
            Assert.That(session.Currency.Meso, Is.EqualTo(1000));
        });
    }

    [Test]
    public void Place_OnACellAnotherInstanceCleared_IsStored() {
        PlotCube first = Place(kept, Cell);
        Assert.That(session.Housing.TryRemoveCube(plot, Cell, out _), Is.True);

        PlotCube again = Place(second, Cell);

        Assert.That(Rows(), Is.EqualTo(new[] { again.Id }));
        Assert.That(first.Id, Is.Not.EqualTo(again.Id));
    }

    [Test]
    public void Layout_LeavesOutTheCellBuiltElsewhere() {
        long elsewhere = BuiltElsewhere(Kept, Cell);
        for (int i = 0; i < 3; i++) {
            session.Item.Furnishing.AddCube(Second);
        }
        var layout = new HomeLayout(1, "layout", 10, 4, DateTimeOffset.UtcNow, new[] { Cell, Beside, new Vector3B(-3, -1, 0) }
            .Select(position => new PlotCube(second, 0) { Position = position, Type = PlotCube.CubeType.Default }).ToList());

        session.Housing.ApplyLayout(plot, layout, isBlueprint: true);

        Assert.Multiple(() => {
            Assert.That(plot.Cubes.Keys, Is.EquivalentTo(new[] { Beside, new Vector3B(-3, -1, 0) }));
            Assert.That(Rows(), Is.EqualTo(plot.Cubes.Values.Select(cube => cube.Id).Append(elsewhere).OrderBy(id => id)));
            Assert.That(Held(Second), Is.EqualTo(1));
            Assert.That(session.Currency.Meso, Is.EqualTo(1000));
        });
    }

    [Test]
    public void ModelHouse_WithACellTwice_BuildsItOnce() {
        var template = new ExportedUgcMapMetadata("1", new Vector3B(-3, -3, 0), [10, 10, 4], [
            new ExportedUgcMapMetadata.Cube(Kept, new Vector3B(0, 0, 0), 0, 0),
            new ExportedUgcMapMetadata.Cube(Second, new Vector3B(0, 0, 0), 0, 0),
            new ExportedUgcMapMetadata.Cube(Second, new Vector3B(1, 0, 0), 0, 0),
        ]);

        session.Housing.InitNewHome("home", template);

        using var context = new Ms2Context(test.Options);
        var cells = context.UgcMapCube.Where(row => row.UgcMapId == plot.Id).AsEnumerable().OrderBy(row => row.X).Select(row => (row.X, row.ItemId)).ToArray();
        Assert.That(cells, Is.EqualTo(new[] { ((sbyte) -3, Kept), ((sbyte) -2, Second) }));
        Assert.That(Held(Second), Is.Zero);
    }
}
