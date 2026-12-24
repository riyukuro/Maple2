using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The interior packages (item function UGCMapPackage): the item use names an exported UGC map, "false" from the
// plain use and "true" after the client's question. The package is used up and its cubes are put in the owner's
// indoor home, each from storage. The item and package ids are made up.
public class UgcMapPackageTests {
    private const int Cube = 50200902, PackageId = 59300901;

    private TestGameSession test = null!;
    private ItemUseHandler handler = null!;
    private Item package = null!;

    // A home of area 5, height 4 and a package of three cubes for 5 x 5 x 4 (byte area x area x height).
    private (GameSession Session, Plot Plot) Start(byte area = 5, byte height = 4, string name = "59300901", bool inHome = true) {
        test = new TestGameSession();
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        test.SetTable(new FurnishingShopTable(new Dictionary<int, FurnishingShopTable.Entry>()));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        // A mesh item, as a designed cube is: it gets an empty template (url "") and a blueprint when made.
        test.Register(TestGameSession.Metadata(Cube) with {
            Mesh = "cube",
            Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false),
            Install = new ItemMetadataInstall(true, 0, 0, false, MapAttribute.none),
        });
        var cache = (Dictionary<string, ExportedUgcMapMetadata>) typeof(MapMetadataStorage)
            .GetField("ExportedUgcCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(test.MapMetadata)!;
        cache["59300901"] = new ExportedUgcMapMetadata("59300901", new Vector3B(-4, -4, 1), [5, 5, 4], [
            new ExportedUgcMapMetadata.Cube(Cube, new Vector3B(0, 0, 0), 0, 0),
            new ExportedUgcMapMetadata.Cube(Cube, new Vector3B(4, 4, 0), 90, 0),
            new ExportedUgcMapMetadata.Cube(Cube, new Vector3B(2, 1, 3), 180, 0),
        ]);
        package = test.Store(TestGameSession.Metadata(PackageId,
            function: new ItemMetadataFunction(ItemFunction.UGCMapPackage, "UGCMapPackage", name, false), type: 10), amount: 2);
        handler = new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! };
        GameSession session = test.Start();
        session.Housing.InitNewHome("home", null);
        session.Player.Value.Home.SetArea(area);
        session.Player.Value.Home.SetHeight(height);
        Plot plot = inHome ? test.EnterHome() : null!;
        test.TakeSent();
        return (session, plot);
    }

    private void Use(GameSession session, string text) => handler.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteLong(package.Uid);
        writer.WriteUnicodeString(text);
    }));

    private int Packages(GameSession session) => session.Item.Inventory.Get(package.Uid)?.Amount ?? 0;

    // A cube where the package puts one: its own cells from the base cell (1 - area, 1 - area, 0).
    private static void Place(GameSession session, Plot plot, sbyte x, sbyte y, sbyte z, UgcItemLook? template = null) {
        session.ItemMetadata.TryGet(Cube, out ItemMetadata? metadata);
        long uid = template == null ? session.Item.Furnishing.AddCube(Cube) : session.Item.Furnishing.AddCube(new PlotCube(metadata!, 0, template) { Type = PlotCube.CubeType.Default });
        Assert.That(session.Housing.TryPlaceCube(new PlotCube(metadata!, uid, template) { Type = PlotCube.CubeType.Default }, plot, metadata!,
            new Vector3B(x, y, z), 0, out _), Is.True);
    }

    [Test]
    public void Install_IntoAnEmptyHome() {
        (GameSession session, Plot plot) = Start();

        Use(session, "false");

        Assert.That(plot.Cubes.Keys.OrderBy(p => (p.X, p.Y, p.Z)).Select(p => (p.X, p.Y, p.Z)), Is.EqualTo(new[] {
            ((sbyte) -4, (sbyte) -4, (sbyte) 0), ((sbyte) -2, (sbyte) -3, (sbyte) 3), ((sbyte) 0, (sbyte) 0, (sbyte) 0),
        }));
        Assert.That(plot.Cubes[new Vector3B(0, 0, 0)].Rotation, Is.EqualTo(90));
        Assert.That(plot.Cubes.Values.All(cube => cube.ItemId == Cube), Is.True);
        Assert.That(Packages(session), Is.EqualTo(1));
        Assert.That(test.Errors, Is.Empty);
        using (var context = new Maple2.Database.Context.Ms2Context(test.Options)) {
            // Stored taken with no session save (a crash keeps the take with what it gave).
            Assert.That(context.Item.Where(row => row.Id == package.Uid && row.OwnerId == test.CharacterId).AsEnumerable().Sum(row => row.Amount), Is.EqualTo(1));
        }
    }

    // The store is refused at the used package or at the set's cubes: the package, the home, its size and the storage
    // are as before, nothing says it was built, and the bracket is closed.
    [TestCase("package")]
    [TestCase("cubes")]
    public void Install_ARefusedStore_LeavesPackageAndHome(string at) {
        (GameSession session, Plot plot) = Start(area: 4, height: 3);
        Place(session, plot, -1, -1, 1);
        PlotCube placed = plot.Cubes[new Vector3B(-1, -1, 1)];
        int stored = session.Item.Furnishing.GetItem(Cube)?.Amount ?? 0;
        test.TakeSent();
        int refused = 0;
        test.FailSave = context => {
            bool refuse = at == "package"
                ? context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any(entry => entry.State != EntityState.Unchanged && entry.Entity.ItemId == PackageId)
                : context.ChangeTracker.Entries<Maple2.Database.Model.UgcMapCube>().Any(entry => entry.State == EntityState.Added);
            refused += refuse ? 1 : 0;
            return refuse;
        };

        Use(session, "true");
        test.FailSave = null;

        List<byte[]> sent = test.TakeSent().ToList();
        byte[] completed = NoticePacket.Message(StringCode.s_ugcmap_package_automatic_creation_completed,
            NoticePacket.Flags.Message | NoticePacket.Flags.Alert).ToArray();
        Home home = session.Player.Value.Home;
        Assert.Multiple(() => {
            Assert.That(refused, Is.EqualTo(1));
            Assert.That(Packages(session), Is.EqualTo(2));
            Assert.That(plot.Cubes.Values, Is.EqualTo(new[] { placed }));
            Assert.That((home.Area, home.Height), Is.EqualTo(((byte) 4, (byte) 3)));
            Assert.That(session.Item.Furnishing.GetItem(Cube)?.Amount ?? 0, Is.EqualTo(stored));
            Assert.That(sent.Any(packet => packet.SequenceEqual(completed)), Is.False);
            Assert.That(sent.Where(packet => TestGameSession.Op(packet) == SendOp.ResponseCube).Select(packet => packet[2]).Where(mode => mode is 32 or 33),
                Is.EqualTo(new byte[] { 32, 33 }));
        });
    }

    // Another instance of the home has a row on one cell of the set: only that cube stays in storage.
    [Test]
    public void Install_ACellTakenElsewhere_KeepsThatCubeInStorage() {
        (GameSession session, Plot plot) = Start();
        using (var context = new Maple2.Database.Context.Ms2Context(test.Options)) {
            context.UgcMapCube.Add(new Maple2.Database.Model.UgcMapCube { UgcMapId = plot.Id, X = 0, Y = 0, Z = 0, ItemId = Cube });
            context.SaveChanges();
        }

        Use(session, "false");

        Assert.Multiple(() => {
            Assert.That(plot.Cubes, Has.Count.EqualTo(2));
            Assert.That(plot.Cubes.ContainsKey(new Vector3B(0, 0, 0)), Is.False);
            Assert.That(session.Item.Furnishing.GetItem(Cube)?.Amount, Is.EqualTo(1));
            Assert.That(Packages(session), Is.EqualTo(1));
        });
    }

    // The cubes go into storage and out again one by one: ResponseCube 32 goes out before the first storage update and
    // 33 after the last, so the client holds its "take item" notices for the build.
    [Test]
    public void Install_BracketsTheStorageUpdates() {
        (GameSession session, _) = Start();

        Use(session, "false");

        List<string> sent = test.TakeSent()
            .Where(packet => TestGameSession.Op(packet) is SendOp.ResponseCube or SendOp.FurnishingStorage)
            .Select(packet => TestGameSession.Op(packet) == SendOp.ResponseCube ? $"cube {packet[2]}" : packet[2] is 3 or 5 ? "storage" : "count")
            .ToList();
        int start = sent.IndexOf("cube 32"), end = sent.IndexOf("cube 33");
        Assert.Multiple(() => {
            Assert.That(start, Is.Not.Negative);
            Assert.That(end, Is.GreaterThan(start));
            Assert.That(sent.Count(entry => entry == "storage"), Is.GreaterThan(0));
            Assert.That(sent.Take(start).Concat(sent.Skip(end + 1)), Does.Not.Contain("storage"));
            Assert.That(sent.Count(entry => entry is "cube 32" or "cube 33"), Is.EqualTo(2));
        });
    }

    // Cubes in the home: the plain use is refused (the client asks first); after a yes they go back to storage.
    [Test]
    public void Install_IntoAHomeWithCubes() {
        (GameSession session, Plot plot) = Start();
        Place(session, plot, -1, -1, 1);

        Use(session, "false");
        Assert.That(plot.Cubes.Keys, Is.EqualTo(new[] { new Vector3B(-1, -1, 1) }));
        Assert.That(Packages(session), Is.EqualTo(2));

        Use(session, "true");
        Assert.That(plot.Cubes, Has.Count.EqualTo(3));
        Assert.That(plot.Cubes.ContainsKey(new Vector3B(-1, -1, 1)), Is.False);
        Assert.That(Packages(session), Is.EqualTo(1));
        // The cleared cube is in storage again; the three placed ones are not.
        Assert.That(session.Item.Furnishing.GetItem(Cube)?.Amount, Is.EqualTo(1));
    }

    // A smaller home: the plain use is refused; after a yes the home grows to the package's size.
    [TestCase((byte) 4, (byte) 4)]
    [TestCase((byte) 5, (byte) 3)]
    public void Install_IntoASmallerHome(byte area, byte height) {
        (GameSession session, Plot plot) = Start(area, height);

        Use(session, "false");
        Assert.That(plot.Cubes, Is.Empty);
        Assert.That(Packages(session), Is.EqualTo(2));

        Use(session, "true");
        Home home = session.Player.Value.Home;
        Assert.That((home.Area, home.Height), Is.EqualTo(((byte) 5, (byte) 4)));
        Assert.That(plot.Cubes, Has.Count.EqualTo(3));
        Assert.That(Packages(session), Is.EqualTo(1));
    }

    // A larger home keeps its size; the cells start from its own base cell.
    [Test]
    public void Install_IntoALargerHome() {
        (GameSession session, Plot plot) = Start(area: 8, height: 6);

        Use(session, "false");

        Home home = session.Player.Value.Home;
        Assert.That((home.Area, home.Height), Is.EqualTo(((byte) 8, (byte) 6)));
        Assert.That(plot.Cubes.ContainsKey(new Vector3B(-7, -7, 0)), Is.True);
        Assert.That(plot.Cubes.ContainsKey(new Vector3B(-3, -3, 0)), Is.True);
    }

    // Out of the home, an unknown package and a bad text: nothing is used.
    [TestCase("field")]
    [TestCase("package")]
    [TestCase("text")]
    public void Install_Refused(string why) {
        (GameSession session, Plot plot) = Start(name: why == "package" ? "59300999" : "59300901", inHome: why != "field");

        Use(session, why == "text" ? "yes" : "true");

        Assert.That(Packages(session), Is.EqualTo(2));
        if (plot != null) {
            Assert.That(plot.Cubes, Is.Empty);
        }
    }

    // Furnishing storage that cannot take the set: refused before the package is used, the home unchanged. With one
    // open slot the three cubes of the set go on one new stack.
    [TestCase(0, false)]
    [TestCase(1, true)]
    public void Install_NeedsStorageRoom(int slots, bool installed) {
        (GameSession session, Plot plot) = Start();
        typeof(FurnishingManager).GetField("storage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(session.Item.Furnishing, new ItemCollection((short) slots));

        Use(session, "false");

        Assert.That(plot.Cubes, Has.Count.EqualTo(installed ? 3 : 0));
        Assert.That(Packages(session), Is.EqualTo(installed ? 1 : 2));
    }

    // A home with a cube and full storage: refused, the cube stays placed (nothing is taken half-way).
    [Test]
    public void Install_KeepsTheHomeWhenStorageIsFull() {
        (GameSession session, Plot plot) = Start();
        Place(session, plot, -1, -1, 1);
        System.Reflection.FieldInfo field = typeof(FurnishingManager).GetField("storage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        field.SetValue(session.Item.Furnishing, new ItemCollection(0));

        Use(session, "true");

        Assert.That(plot.Cubes.Keys, Is.EqualTo(new[] { new Vector3B(-1, -1, 1) }));
        Assert.That(Packages(session), Is.EqualTo(2));
    }

    // Two cubes of one design in the home: they go back to storage on one stack that keeps the design, so storage
    // takes them and the set with two open slots and not with one.
    [TestCase(1, false)]
    [TestCase(2, true)]
    public void Install_DesignedCubesShareAStack(int slots, bool installed) {
        (GameSession session, Plot plot) = Start();
        System.Reflection.FieldInfo field = typeof(FurnishingManager).GetField("storage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        field.SetValue(session.Item.Furnishing, new ItemCollection(4));
        Place(session, plot, -1, -1, 1, new UgcItemLook { Url = "u" });
        Place(session, plot, -2, -2, 1, new UgcItemLook { Url = "u" });
        Assert.That(plot.Cubes.Values.Select(cube => cube.Template?.Url), Is.EqualTo(new[] { "u", "u" }));
        field.SetValue(session.Item.Furnishing, new ItemCollection((short) slots));

        Use(session, "true");

        Assert.That(plot.Cubes, Has.Count.EqualTo(installed ? 3 : 2));
        Assert.That(Packages(session), Is.EqualTo(installed ? 1 : 2));
        if (installed) {
            var storage = (ItemCollection) field.GetValue(session.Item.Furnishing)!;
            Item designed = storage.Single(item => item.Template?.Url == "u");
            Assert.That(designed.Amount, Is.EqualTo(2));
        }
    }

    // A furnishing added to storage with a design keeps it, and joins only a stack of that design.
    [Test]
    public void AddStorage_KeepsTheDesign() {
        (GameSession session, _) = Start();
        session.ItemMetadata.TryGet(Cube, out ItemMetadata? metadata);
        var look = new UgcItemLook { Url = "u" };
        long designed = session.Item.Furnishing.AddCube(new PlotCube(metadata!, 0, look) { Type = PlotCube.CubeType.Default });
        long again = session.Item.Furnishing.AddCube(new PlotCube(metadata!, 0, new UgcItemLook { Url = "u" }) { Type = PlotCube.CubeType.Default });
        long plain = session.Item.Furnishing.AddCube(Cube);

        Assert.That(again, Is.EqualTo(designed));
        Assert.That(plain, Is.Not.EqualTo(designed));
        var storage = (ItemCollection) typeof(FurnishingManager).GetField("storage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(session.Item.Furnishing)!;
        Item item = storage.Single(stored => stored.Uid == designed);
        Assert.That((item.Template?.Url, item.Amount), Is.EqualTo(("u", 2)));
        Assert.That(item.Template, Is.Not.SameAs(look));
    }

    // A package without a size: the plain use is refused (the client asks indoorSizeDifferent); "true" builds it and
    // keeps the home's size.
    [Test]
    public void Install_APackageWithoutASize() {
        (GameSession session, Plot plot) = Start();
        var cache = (Dictionary<string, ExportedUgcMapMetadata>) typeof(MapMetadataStorage)
            .GetField("ExportedUgcCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(test.MapMetadata)!;
        cache["59300901"] = cache["59300901"] with { IndoorSize = [] };

        Use(session, "false");
        Assert.That(plot.Cubes, Is.Empty);
        Assert.That(Packages(session), Is.EqualTo(2));

        Use(session, "true");
        Home home = session.Player.Value.Home;
        Assert.That((home.Area, home.Height), Is.EqualTo(((byte) 5, (byte) 4)));
        Assert.That(plot.Cubes, Has.Count.EqualTo(3));
        Assert.That(Packages(session), Is.EqualTo(1));
    }

    // Stacks join the first stack of the same item and url (a maid item only an empty one) while it has room; else
    // they take a new slot.
    [Test]
    public void StorageTakes() {
        var a = new UgcMapPackageRules.Stack(1, null, false, 1, 3);
        Assert.That(UgcMapPackageRules.StorageTakes([a with { Amount = 1 }], 0, [a, a]), Is.True);
        Assert.That(UgcMapPackageRules.StorageTakes([a with { Amount = 2 }], 0, [a, a]), Is.False);
        Assert.That(UgcMapPackageRules.StorageTakes([], 1, [a, a, a]), Is.True);
        Assert.That(UgcMapPackageRules.StorageTakes([], 1, [a, a with { ItemId = 2 }]), Is.False);
        Assert.That(UgcMapPackageRules.StorageTakes([], 1, [a, a with { Url = "u" }]), Is.False);
        Assert.That(UgcMapPackageRules.StorageTakes([], 1, [a, a with { Url = "" }]), Is.True);
        Assert.That(UgcMapPackageRules.StorageTakes([], 1, [a with { Url = "u" }, a with { Url = "u" }]), Is.True);
        var maid = new UgcMapPackageRules.Stack(5, null, true, 1, 9);
        Assert.That(UgcMapPackageRules.StorageTakes([maid with { Amount = 0 }], 1, [maid, maid]), Is.True);
        Assert.That(UgcMapPackageRules.StorageTakes([maid with { Amount = 1 }], 1, [maid, maid]), Is.False);
    }

    [TestCase(true, 4, 3, 5, null)]
    [TestCase(false, 5, 4, 0, null)]
    [TestCase(false, 4, 4, 0, StringCode.s_err_ugcmap_package_not_a_indoor_for_this_package_item)]
    [TestCase(false, 5, 3, 0, StringCode.s_err_ugcmap_package_not_a_indoor_for_this_package_item)]
    [TestCase(false, 9, 9, 1, StringCode.s_err_ugcmap_package_clear_indoor_first)]
    public void Refusal(bool confirmed, int area, int height, int cubes, StringCode? expected) {
        Assert.That(UgcMapPackageRules.Refusal(confirmed, area, height, cubes, ((byte) 5, (byte) 4)), Is.EqualTo(expected));
    }

    [Test]
    public void Refusal_WithoutASize() {
        Assert.That(UgcMapPackageRules.Refusal(false, 9, 9, 0, null), Is.EqualTo(StringCode.s_err_ugcmap_package_not_a_indoor_for_this_package_item));
        Assert.That(UgcMapPackageRules.Refusal(true, 9, 9, 0, null), Is.Null);
    }

    [Test]
    public void SizeAndOrigin() {
        Assert.That(UgcMapPackageRules.Size(new ExportedUgcMapMetadata("x", default, [13, 13, 4], [])), Is.EqualTo(((byte) 13, (byte) 4)));
        Assert.That(UgcMapPackageRules.Size(new ExportedUgcMapMetadata("x", default, [], [])), Is.Null);
        Assert.That(UgcMapPackageRules.Origin(10), Is.EqualTo(new Vector3B(-9, -9, 0)));
        Assert.That(UgcMapPackageRules.Confirmed("true"), Is.True);
        Assert.That(UgcMapPackageRules.Confirmed("x"), Is.Null);
    }
}
