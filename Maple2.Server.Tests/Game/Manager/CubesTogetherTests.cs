using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;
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
    public void TearDown() => test.FailSave = null;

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
}
