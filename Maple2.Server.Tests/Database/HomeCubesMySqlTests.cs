using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MySqlConnector;

namespace Maple2.Server.Tests.Database;

// A full home on MySQL: a layout apply and a clear run on the field's thread, so the field stands still for as long as
// their stores take. Each prints its time, and the rows must agree with the plot and the storage afterwards.
// Runs only when MS2_TEST_GAME_DB holds the connection string of a scratch MySQL game database. The items are made up.
public class HomeCubesMySqlTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
    private const int FirstItem = 50410000, Kinds = 100, PackageId = 59300902, Top = 11400001, Bottom = 11500001, Area = 12, Layers = 8, Total = Area * Area * Layers;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private DbContextOptions options = null!;
    private readonly CommandHook commands = new();
    private RequestCubeHandler handler = null!;
    private IDisposable? held;
    private Plot plot = null!;
    private long plotRow;
    private ItemMetadata[] furniture = null!;

    [SetUp]
    public void SetUp() {
        if (Connection == null) {
            Assert.Ignore("the time of a full home's stores needs a real database: set MS2_TEST_GAME_DB");
        }
        options = new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).AddInterceptors(commands).Options;
        test = new TestGameSession(options);
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        furniture = Enumerable.Range(FirstItem, Kinds).Select(id => TestGameSession.Metadata(id) with {
            Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false),
            Install = new ItemMetadataInstall(true, 0, 0, false, MapAttribute.none),
        }).ToArray();
        test.SetTable(new FurnishingShopTable(furniture.ToDictionary(item => item.Id,
            item => new FurnishingShopTable.Entry(item.Id, true, FurnishingCurrencyType.Meso, 10))));
        test.Register(furniture);
        held = GameStorage.HoldOwners(test.AccountId, test.CharacterId);
        test.Start();
        session.Housing.InitNewHome("home", null);
        session.Player.Value.Home.SetArea(Area);
        session.Player.Value.Home.SetHeight(Layers);
        session.Currency.Meso = 1_000_000;
        plot = test.EnterHome();
        using (var context = new Ms2Context(options)) {
            // The home's own plot row, which the cube rows refer to.
            var row = new Maple2.Database.Model.UgcMap { OwnerId = test.AccountId, MapId = plot.MapId, Number = plot.Number, Indoor = true };
            context.UgcMap.Add(row);
            context.SaveChanges();
            plot.Id = plotRow = row.Id;
        }
        session.Field!.Players.Clear();
        typeof(GameSession).GetField("<SeatRelease>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, new SeatReleaseEcho());
        handler = new RequestCubeHandler { TableMetadata = test.TableMetadata };
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() {
        DatabaseRequest<Ms2Context>.CommitFault = null;
        commands.Before = null;
        if (Connection != null && test != null) {
            using var context = new Ms2Context(options);
            long[] slots = session.Player.Value.Home.Layouts.Select(layout => layout.Uid).ToArray();
            context.HomeLayout.Where(row => slots.Contains(row.Uid)).ExecuteDelete();
            context.UgcMapCube.Where(row => row.ItemId >= FirstItem && row.ItemId < FirstItem + Kinds).ExecuteDelete();
            context.UgcMap.Where(row => row.Id == plotRow).ExecuteDelete();
            context.Item.Where(row => row.ItemId >= FirstItem && row.ItemId < FirstItem + Kinds || row.ItemId == Top || row.ItemId == Bottom || row.ItemId == PackageId).ExecuteDelete();
        }
        held?.Dispose();
        held = null;
    }

    private HomeLayout FullHome() {
        var cubes = new List<PlotCube>();
        for (int i = 0; i < Total; i++) {
            cubes.Add(new PlotCube(furniture[i % Kinds], 0) {
                Position = new Vector3B(-(i % Area), -(i / Area % Area), 1 + i / (Area * Area)),
                Type = PlotCube.CubeType.Default,
            });
        }
        return new HomeLayout(1, "layout", Area, Layers, DateTimeOffset.UtcNow, cubes);
    }

    private (int Cubes, int Stored) Rows() {
        using var context = new Ms2Context(options);
        return (context.UgcMapCube.Count(row => row.UgcMapId == plot.Id),
            context.Item.Where(row => row.OwnerId == test.AccountId && row.ItemId >= FirstItem && row.ItemId < FirstItem + Kinds).Sum(row => row.Amount));
    }

    // How often the text stands in the statements the action sends: a batch counts each of its statements.
    private int Statements(string text, Action action) {
        int count = 0;
        commands.Before = command => count += command.CommandText.Split(text).Length - 1;
        action();
        commands.Before = null;
        return count;
    }

    private void SaveLayout(int slot, string name) => handler.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(46);
        writer.WriteInt(slot);
        writer.WriteUnicodeString(name);
    }));

    // A full home stored as a layout, on the field's thread too: one INSERT for its cubes, whose rows are the cubes in
    // their order.
    [Test]
    public void AFullHomeAsALayout_IsOneInsert() {
        session.Housing.ApplyLayout(plot, FullHome(), isBlueprint: true);
        Assume.That(plot.Cubes, Has.Count.EqualTo(Total));
        int turn = 0;
        foreach (PlotCube cube in plot.Cubes.Values) {
            cube.Rotation = 90 * (turn++ % 4);
        }

        double time = 0;
        int inserts = Statements("INSERT INTO `home-layout-cube`", () => time = Time(() => SaveLayout(1, "full")));

        TestContext.Progress.WriteLine($"full home of {Total} cubes as a layout: {time:F0} ms, {inserts} inserts");
        using var context = new Ms2Context(options);
        long uid = session.Player.Value.Home.Layouts.Single().Uid;
        var rows = context.UgcCubeLayout.AsNoTracking().Where(row => row.HomeLayoutId == uid).OrderBy(row => row.Id)
            .Select(row => new { row.ItemId, row.X, row.Y, row.Z, row.Rotation }).ToList();
        Assert.Multiple(() => {
            Assert.That(rows.Select(row => (row.ItemId, new Vector3B(row.X, row.Y, row.Z), row.Rotation)),
                Is.EqualTo(plot.Cubes.Values.Select(cube => (cube.ItemId, cube.Position, cube.Rotation))));
            Assert.That(session.Player.Value.Home.Layouts.Single().Cubes, Has.Count.EqualTo(Total));
            // The one INSERT is sent on the connection itself, past the hook; the save's own would be counted.
            Assert.That(inserts, Is.LessThanOrEqualTo(1));
        });
    }

    // A function cube the session and the storage know.
    private FunctionCubeMetadata Function(int id, ConfigurableCubeType type) {
        var function = new FunctionCubeMetadata(id, 0, type, InteractCubeState.Available, InteractCubeControlType.None, [], 0, null);
        ((IDictionary<int, FunctionCubeMetadata>) typeof(FunctionCubeMetadataStorage).GetField("FunctionCubeMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session.FunctionCubeMetadata)!)[id] = function;
        typeof(GameStorage).GetField("functionCubeMetadata", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Storage, session.FunctionCubeMetadata);
        return function;
    }

    // 3,000 cubes with a full notice are 21 MB of rows, more than a database with room for 16 MB takes in one statement.
    [Test]
    public void ALayoutLargerThanAPacket_IsStored() {
        const int count = 3000;
        string notice = new('\uAC00', HomeEditRules.MaxNoticeLength);
        FunctionCubeMetadata function = Function(FirstItem, ConfigurableCubeType.UGCNotice);
        var cubes = new List<PlotCube>();
        for (int i = 0; i < count; i++) {
            var position = new Vector3B(-(i % 25), -(i / 25 % 25), 1 + i / (25 * 25));
            cubes.Add(new PlotCube(furniture[i % Kinds], 0) {
                Position = position,
                Type = PlotCube.CubeType.Default,
                Interact = new InteractCube($"4_{position.ConvertToInt()}", function, null, new CubeNoticeSettings { Notice = notice }),
            });
        }
        using var admin = new MySqlConnection(Connection);
        admin.Open();
        long before = Convert.ToInt64(new MySqlCommand("SELECT @@global.max_allowed_packet", admin).ExecuteScalar());
        new MySqlCommand("SET GLOBAL max_allowed_packet=16777216", admin).ExecuteNonQuery();
        MySqlConnection.ClearAllPools(); // a connection keeps the size it was opened with
        try {
            HomeLayout? stored;
            using (GameStorage.Request db = test.Storage.Context()) {
                stored = db.SaveHomeLayout(new HomeLayout(1, "large", 25, 5, DateTimeOffset.UtcNow, cubes));
            }
            Assert.That(stored, Is.Not.Null);
            session.Player.Value.Home.Layouts.Add(stored!); // removed with the test's others
            using var context = new Ms2Context(options);
            Assert.That(context.UgcCubeLayout.Where(row => row.HomeLayoutId == stored!.Uid).OrderBy(row => row.Id).Select(row => new { row.X, row.Y, row.Z })
                .AsEnumerable().Select(row => new Vector3B(row.X, row.Y, row.Z)), Is.EqualTo(cubes.Select(cube => cube.Position)));
        } finally {
            new MySqlCommand($"SET GLOBAL max_allowed_packet={before}", admin).ExecuteNonQuery();
            MySqlConnection.ClearAllPools();
        }
    }

    // The cubes of a layout that cannot be stored leave no layout behind, and what the caller wrote before stays.
    [Test]
    public void ALayoutWhoseCubesFail_LeavesNoRow([Values] bool inTransaction) {
        using var context = new Ms2Context(options);
        int before = context.HomeLayout.Count();
        // The database refuses the last cube. The trigger goes once the transaction that used its table has ended.
        HomeLayout layout = FullHome();
        layout.Cubes[^1].Rotation = 45;
        context.Database.ExecuteSqlRaw("CREATE TRIGGER `layout-test` BEFORE INSERT ON `home-layout-cube` FOR EACH ROW "
            + "IF NEW.Rotation = 45 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'refused'; END IF");
        try {
            using GameStorage.Request db = test.Storage.Context();
            if (inTransaction) {
                db.BeginTransaction();
                Assert.That(db.CreateCube(plot, new PlotCube(furniture[0], 0) { Position = new Vector3B(-1, -1, 1), Type = PlotCube.CubeType.Construction }), Is.Not.Null);
            }
            Assert.That(db.SaveHomeLayout(layout), Is.Null);
            if (inTransaction) {
                Assert.That(db.Commit(), Is.True);
            }
        } finally {
            context.Database.ExecuteSqlRaw("DROP TRIGGER `layout-test`");
        }
        Assert.That(context.HomeLayout.Count(), Is.EqualTo(before));
        Assert.That(Rows().Cubes, Is.EqualTo(inTransaction ? 1 : 0));
    }

    // A full plot given up, whose cubes join the stacks in storage: those stacks and the maids of the cubes are read in
    // a query each, not in one for every cube.
    [Test]
    public void AFullPlotGivenUp_ReadsTogether() {
        for (int i = 0; i < Total + Kinds; i++) {
            session.Item.Furnishing.AddCube(furniture[i % Kinds].Id);
        }
        using (GameStorage.Request db = test.Storage.Context()) {
            session.Item.Furnishing.Save(db);
        }
        session.Housing.ApplyLayout(plot, FullHome(), isBlueprint: true);
        Assume.That(plot.Cubes, Has.Count.EqualTo(Total));

        double time = 0;
        ICollection<PlotCube>? kept = null;
        int reads = Statements("SELECT `", () => time = Time(() => {
            using GameStorage.Request db = test.Storage.Context();
            kept = db.SaveCubes(plot, [], session.CharacterId, [], cubes => session.Item.Furnishing.PlanReturn(cubes, session.CharacterId));
        }));

        TestContext.Progress.WriteLine($"full plot of {Total} cubes given up: {time:F0} ms, {reads} reads");
        Assert.That(kept, Is.Empty);
        Assert.That(Rows(), Is.EqualTo((0, Total + Kinds)));
        Assert.That(reads, Is.LessThan(30));
    }

    private sealed class CommandHook : DbCommandInterceptor {
        public Action<DbCommand>? Before;

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) {
            Before?.Invoke(command);
            return result;
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
                                                                          InterceptionResult<DbDataReader> result) {
            Before?.Invoke(command);
            return result;
        }
    }

    private static double Time(Action action) {
        long start = Stopwatch.GetTimestamp();
        action();
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    // stocked: how many of the cubes are in storage before the apply; the rest are bought in it.
    [TestCase(Total)]
    [TestCase(0)]
    public void FullHome_AppliedThenCleared(int stocked) {
        for (int i = 0; i < stocked; i++) {
            session.Item.Furnishing.AddCube(furniture[i % Kinds].Id);
        }
        using (GameStorage.Request db = test.Storage.Context()) {
            session.Item.Furnishing.Save(db);
        }
        HomeLayout layout = FullHome();
        test.TakeSent();

        double apply = Time(() => session.Housing.ApplyLayout(plot, layout, isBlueprint: true));
        int applied = plot.Cubes.Count;
        (int Cubes, int Stored) afterApply = Rows();
        test.TakeSent();
        double clear = Time(() => handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(31))));
        (int Cubes, int Stored) afterClear = Rows();

        TestContext.Progress.WriteLine($"full home of {Total} cubes, {stocked} from storage: apply {apply:F0} ms, clear {clear:F0} ms");
        Assert.Multiple(() => {
            Assert.That(applied, Is.EqualTo(Total));
            Assert.That(afterApply, Is.EqualTo((Total, 0)));
            Assert.That(plot.Cubes, Is.Empty);
            Assert.That(afterClear, Is.EqualTo((0, Total)));
        });
    }

    // Two interior packages in the bag, each a set of the given cubes.
    private Item AddPackage(IEnumerable<PlotCube> cubes, byte height) {
        var cache = (Dictionary<string, ExportedUgcMapMetadata>) typeof(MapMetadataStorage)
            .GetField("ExportedUgcCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(test.MapMetadata)!;
        cache[$"{PackageId}"] = new ExportedUgcMapMetadata($"{PackageId}", default, [Area, Area, height], cubes.Select(cube =>
            new ExportedUgcMapMetadata.Cube(cube.ItemId, new Vector3B(cube.Position.X + Area - 1, cube.Position.Y + Area - 1, cube.Position.Z), 0, 0)).ToList());
        ItemMetadata metadata = TestGameSession.Metadata(PackageId,
            function: new ItemMetadataFunction(ItemFunction.UGCMapPackage, "UGCMapPackage", $"{PackageId}", false), type: 10);
        test.Register(metadata);
        Assert.That(session.Item.Inventory.Add(new Item(metadata, 1, 2), commit: true), Is.True);
        // The stack in the bag, which has the row: not always the item that was added.
        Item item = session.Item.Inventory.Find(PackageId).Single();
        Assert.That((item.Amount, PackageRow(item)), Is.EqualTo((2, 2)));
        return item;
    }

    private void UsePackage(Item item) =>
        new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! }
            .Handle(session, TestGameSession.Packet(writer => {
                writer.WriteLong(item.Uid);
                writer.WriteUnicodeString("true");
            }));

    private int PackageRow(Item item) {
        using var context = new Ms2Context(options);
        return context.Item.Where(row => row.Id == item.Uid).Select(row => row.Amount).AsEnumerable().Sum();
    }

    private (byte Area, byte Height) HomeRow() {
        using var context = new Ms2Context(options);
        Maple2.Database.Model.Home row = context.Home.AsNoTracking().Single(home => home.AccountId == test.AccountId);
        return (row.Area, row.Height);
    }

    // An interior package over a full home: every cube goes back and as many are placed, in one store.
    [Test]
    public void FullHome_ReplacedByAPackage() {
        session.Housing.ApplyLayout(plot, FullHome(), isBlueprint: true);
        Assume.That(plot.Cubes, Has.Count.EqualTo(Total));
        HashSet<long> old = plot.Cubes.Values.Select(cube => cube.Id).ToHashSet();
        Item package = AddPackage(FullHome().Cubes, Layers);
        test.TakeSent();

        double install = Time(() => UsePackage(package));

        TestContext.Progress.WriteLine($"interior package of {Total} cubes over a full home: {install:F0} ms");
        Assert.Multiple(() => {
            Assert.That(plot.Cubes, Has.Count.EqualTo(Total));
            Assert.That(plot.Cubes.Values.Any(cube => old.Contains(cube.Id)), Is.False);
            Assert.That(Rows(), Is.EqualTo((Total, Total)));
            Assert.That(PackageRow(package), Is.EqualTo(1));
        });
    }

    // The commit of an interior package throws. Not landed: package, cubes, storage and size are as before, in memory
    // and in the rows, and the next use builds the set. Landed: it is built, once.
    [Test]
    public void APackagesCommitThrows_AllOrNothing([Values] bool afterItLanded) {
        const int count = 60, placed = 25;
        const byte height = Layers + 1;
        session.Housing.ApplyLayout(plot, new HomeLayout(1, "layout", Area, Layers, DateTimeOffset.UtcNow, FullHome().Cubes.Take(placed).ToList()), isBlueprint: true);
        Assume.That(plot.Cubes, Has.Count.EqualTo(placed));
        using (GameStorage.Request db = test.Storage.Context()) {
            Assume.That(db.SaveHome(session.Player.Value.Home), Is.True);
        }
        PlotCube[] old = plot.Cubes.Values.ToArray();
        Item package = AddPackage(FullHome().Cubes.Take(count), height);

        ThrowOnCommit(afterItLanded);
        UsePackage(package);
        bool threw = DatabaseRequest<Ms2Context>.CommitFault == null;
        PlotCube[] after = plot.Cubes.Values.ToArray();
        (int Cubes, int Stored) rows = Rows();
        (int Bag, int Row) packages = (package.Amount, PackageRow(package));
        (byte Area, byte Height) home = (session.Player.Value.Home.Area, session.Player.Value.Home.Height), homeRow = HomeRow();
        if (!afterItLanded) {
            UsePackage(package);
        }

        Assert.Multiple(() => {
            Assert.That(threw, Is.True);
            Assert.That(session.StoreUnknown, Is.False);
            Assert.That(rows, Is.EqualTo(afterItLanded ? (count, placed) : (placed, 0)));
            Assert.That(packages, Is.EqualTo(afterItLanded ? (1, 1) : (2, 2)));
            Assert.That(home, Is.EqualTo((Convert.ToByte(Area), afterItLanded ? height : Convert.ToByte(Layers))));
            Assert.That(homeRow, Is.EqualTo(home));
            if (!afterItLanded) {
                Assert.That(after, Is.EquivalentTo(old));
            }
            Assert.That(plot.Cubes, Has.Count.EqualTo(count));
            Assert.That(Rows(), Is.EqualTo((count, placed)));
            Assert.That((package.Amount, PackageRow(package)), Is.EqualTo((1, 1)));
            Assert.That(HomeRow().Height, Is.EqualTo(height));
        });
    }

    // The store of all cubes is refused at its last save, with the cube rows already sent: the database gives them all
    // back, and the cubes go one by one with nothing placed, charged or stored twice.
    [Test]
    public void NotStoredTogether_LeavesNothingBehind_AndGoesOneByOne() {
        const int count = 60, stocked = 25;
        for (int i = 0; i < stocked; i++) {
            session.Item.Furnishing.AddCube(furniture[i].Id);
        }
        using (GameStorage.Request db = test.Storage.Context()) {
            session.Item.Furnishing.Save(db);
        }
        var layout = new HomeLayout(1, "layout", Area, Layers, DateTimeOffset.UtcNow, FullHome().Cubes.Take(count).ToList());
        int refused = 0;
        test.FailSave = context => {
            bool refuse = context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Count(entry => entry.State is EntityState.Modified) > 1;
            refused += refuse ? 1 : 0;
            return refuse;
        };

        test.TakeSent();
        session.Housing.ApplyLayout(plot, layout, isBlueprint: true);
        int notices = PurchaseNotices();
        (int Cubes, int Stored) afterApply = Rows();
        int applied = plot.Cubes.Count, refusedApply = refused;
        long paid = 1_000_000 - session.Currency.Meso;
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(31)));
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That((refusedApply, refused), Is.EqualTo((1, 2)));
            Assert.That(applied, Is.EqualTo(count));
            Assert.That(afterApply, Is.EqualTo((count, 0)));
            Assert.That(paid, Is.EqualTo((count - stocked) * 10));
            Assert.That(notices, Is.EqualTo(count - stocked), "one notice for each cube bought");
            Assert.That(plot.Cubes, Is.Empty);
            Assert.That(Rows(), Is.EqualTo((0, count)));
        });
    }

    // The "bought" notices (mode 10) the session sent since the last look.
    private int PurchaseNotices() {
        byte[] notice = CubePacket.PurchaseCube(session.Player.ObjectId).ToArray();
        return test.TakeSent().Count(packet => packet.SequenceEqual(notice));
    }

    // The next commit throws: before it reached the database, or after it landed.
    private static void ThrowOnCommit(bool afterIt) {
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (after == afterIt) {
                DatabaseRequest<Ms2Context>.CommitFault = null;
                throw new InvalidOperationException("the commit's answer was lost");
            }
        };
    }

    // The commit of all cubes throws. The cube rows tell which way it ended: kept, or gone and stored one by one.
    // Either way each cube is there once, and paid once.
    [Test]
    public void TheCommitThrows_NothingIsLostOrDoubled([Values] bool afterItLanded) {
        const int count = 60, stocked = 25;
        for (int i = 0; i < stocked; i++) {
            session.Item.Furnishing.AddCube(furniture[i].Id);
        }
        using (GameStorage.Request db = test.Storage.Context()) {
            session.Item.Furnishing.Save(db);
        }
        var layout = new HomeLayout(1, "layout", Area, Layers, DateTimeOffset.UtcNow, FullHome().Cubes.Take(count).ToList());

        test.TakeSent();
        ThrowOnCommit(afterItLanded);
        session.Housing.ApplyLayout(plot, layout, isBlueprint: true);
        int notices = PurchaseNotices();
        bool applyThrew = DatabaseRequest<Ms2Context>.CommitFault == null;
        (int Cubes, int Stored) afterApply = Rows();
        int applied = plot.Cubes.Count;
        long paid = 1_000_000 - session.Currency.Meso;
        ThrowOnCommit(afterItLanded);
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(31)));
        bool clearThrew = DatabaseRequest<Ms2Context>.CommitFault == null;

        Assert.Multiple(() => {
            Assert.That((applyThrew, clearThrew), Is.EqualTo((true, true)));
            Assert.That(applied, Is.EqualTo(count));
            Assert.That(afterApply, Is.EqualTo((count, 0)));
            Assert.That(paid, Is.EqualTo((count - stocked) * 10));
            Assert.That(notices, Is.EqualTo(count - stocked), "one notice for each cube bought");
            Assert.That(plot.Cubes, Is.Empty);
            Assert.That(Rows(), Is.EqualTo((0, count)));
            Assert.That(session.StoreUnknown, Is.False);
        });
    }

    // A dressed mannequin goes back to storage: its items leave it in the transaction that stores the cube's return.
    // Each item is on the mannequin or with its owner, once, however the commit ends.
    [TestCase("stored")]
    [TestCase("not landed")]
    [TestCase("landed, answer lost")]
    [TestCase("away")]
    public void AMannequinGoesBack_ItsItemsAreThereOnce(string commit) {
        ItemMetadata top = TestGameSession.Metadata(Top, EquipSlot.CL), bottom = TestGameSession.Metadata(Bottom, EquipSlot.PA);
        test.Register(top, bottom);
        FieldManager field = session.Field!;
        FieldInfo dolls = typeof(FieldManager).GetField("fittingDolls", BindingFlags.Instance | BindingFlags.NonPublic)!;
        dolls.SetValue(field, Activator.CreateInstance(dolls.FieldType)); // the test's field is made without it
        var interact = new InteractCube("func_cube_doll", new FunctionCubeMetadata(1001, 0, default, default, InteractCubeControlType.None, [], 0, null) {
            FittingDoll = new FunctionCubeMetadata.FittingDollData(Gender.Male, 0),
        }, null, null);
        var position = new Vector3B(-1, -1, 1);
        long itemUid = session.Item.Furnishing.AddCube(furniture[0].Id);
        PlotCube cube;
        long[] worn;
        const long otherCharacter = 4_000_000_000_001;
        using (GameStorage.Request db = test.Storage.Context()) {
            cube = db.CreateCube(plot, new PlotCube(furniture[0]) { Position = position, Type = PlotCube.CubeType.Construction })!;
            worn = [
                db.CreateItem(cube.Id, new Item(top) { Group = ItemGroup.FittingDoll, Slot = (short) EquipSlot.CL })!.Uid,
                db.CreateItem(cube.Id, new Item(bottom) {
                    Group = ItemGroup.FittingDoll, Slot = (short) EquipSlot.PA, Transfer = new ItemTransfer(binding: new ItemBinding(otherCharacter, "other")),
                })!.Uid,
            ];
        }
        cube.Interact = interact;
        Assert.That(session.Item.Furnishing.TryAddCube(itemUid, cube), Is.True);
        plot.Cubes[position] = cube;
        field.AddFieldFunctionInteract(cube, plot, announce: false);
        Assert.That(field.GetFittingDoll(cube.Id)!.Items, Has.Count.EqualTo(2));

        if (commit == "away") {
            DatabaseRequest<Ms2Context>.CommitFault = after => {
                if (!after) {
                    throw new InvalidOperationException("the database is away");
                }
            };
        } else if (commit != "stored") {
            ThrowOnCommit(commit != "not landed");
        }
        bool removed = session.Housing.TryRemoveCube(plot, position, out _);
        DatabaseRequest<Ms2Context>.CommitFault = null;

        using var context = new Ms2Context(options);
        long[] owners = worn.Select(uid => context.Item.AsNoTracking().Single(row => row.Id == uid).OwnerId).ToArray();
        bool stored = commit is "stored" or "landed, answer lost";
        Assert.Multiple(() => {
            Assert.That(removed, Is.EqualTo(stored));
            Assert.That(context.UgcMapCube.AsNoTracking().Any(row => row.Id == cube.Id), Is.EqualTo(!stored));
            Assert.That(owners, Is.EqualTo(stored ? new[] { test.CharacterId, otherCharacter } : [cube.Id, cube.Id]));
            Assert.That(session.Item.Inventory.Get(worn[0]) != null, Is.EqualTo(stored), "in the bag");
            Assert.That(session.Item.Inventory.Get(worn[1]), Is.Null, "the other character's");
            Assert.That(field.GetFittingDoll(cube.Id)?.Items.Values.Select(item => item.Uid), stored ? Is.Null : Is.EquivalentTo(worn));
        });
    }

    // The mannequin's cube goes on another channel while an item is put on it, or swapped with its own: the put on waits
    // for that and finds the cube gone, so no row stays on a removed cube.
    [Test]
    public void PutOnAMannequin_WaitsForTheCubesRemoval([Values] bool swap) {
        test.Register(TestGameSession.Metadata(Top, EquipSlot.CL));
        PlotCube cube;
        Item held;
        using (GameStorage.Request db = test.Storage.Context()) {
            cube = db.CreateCube(plot, new PlotCube(furniture[0]) { Position = new Vector3B(-1, -1, 1), Type = PlotCube.CubeType.Construction })!;
            held = db.CreateItem(test.CharacterId, new Item(TestGameSession.Metadata(Top, EquipSlot.CL)))!;
        }
        held.Group = ItemGroup.FittingDoll;
        Task<ItemMove> move;
        using (var context = new Ms2Context(options)) {
            using var removal = context.Database.BeginTransaction();
            Assert.That(context.UgcMapCube.Where(row => row.Id == cube.Id).ExecuteDelete(), Is.EqualTo(1));
            move = Task.Run(() => {
                using GameStorage.Request db = test.Storage.Context();
                return swap ? db.SwapFittingDoll(cube.Id, plot.Id, test.CharacterId, [held], []) : db.PutOnFittingDoll(held, cube.Id, plot.Id);
            });
            Assert.That(move.Wait(500), Is.False);
            removal.Commit();
        }

        Assert.That(move.Wait(30_000), Is.True);
        Assert.That(move.Result, Is.EqualTo(ItemMove.TargetGone));
        using var after = new Ms2Context(options);
        Assert.That(after.Item.AsNoTracking().Single(row => row.Id == held.Uid).OwnerId, Is.EqualTo(test.CharacterId));
    }

    // An item put on through another channel after the cube's return began, before the mannequin's items are read:
    // it goes back to its owner with the others.
    [Test]
    public void AMannequinGoesBack_WithAnItemPutOnMeanwhile() {
        ItemMetadata top = TestGameSession.Metadata(Top, EquipSlot.CL);
        test.Register(top);
        FieldManager field = session.Field!;
        FieldInfo dolls = typeof(FieldManager).GetField("fittingDolls", BindingFlags.Instance | BindingFlags.NonPublic)!;
        dolls.SetValue(field, Activator.CreateInstance(dolls.FieldType)); // the test's field is made without it
        var position = new Vector3B(-1, -1, 1);
        long itemUid = session.Item.Furnishing.AddCube(furniture[0].Id);
        session.Item.Furnishing.AddCube(furniture[0].Id); // one stays, so the cube's own expiry makes a new storage row
        PlotCube cube;
        Item late;
        using (GameStorage.Request db = test.Storage.Context()) {
            cube = db.CreateCube(plot, new PlotCube(furniture[0]) { Position = position, Type = PlotCube.CubeType.Construction })!;
            late = db.CreateItem(test.CharacterId, new Item(top))!;
        }
        cube.Interact = new InteractCube("func_cube_doll", new FunctionCubeMetadata(1001, 0, default, default, InteractCubeControlType.None, [], 0, null) {
            FittingDoll = new FunctionCubeMetadata.FittingDollData(Gender.Male, 0),
        }, null, null);
        Assert.That(session.Item.Furnishing.TryAddCube(itemUid, cube), Is.True);
        cube.ExpiryTime = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds();
        plot.Cubes[position] = cube;
        field.AddFieldFunctionInteract(cube, plot, announce: false);
        late.Group = ItemGroup.FittingDoll;
        late.Slot = (short) EquipSlot.CL;
        ItemMove? put = null;
        // The return's save after the new row's, whose id its transaction has read.
        test.FailSave = context => {
            if (context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added)) {
                return false;
            }
            test.FailSave = null;
            using GameStorage.Request other = test.Storage.Context();
            put = other.PutOnFittingDoll(late, cube.Id, plot.Id);
            return false;
        };

        bool removed = session.Housing.TryRemoveCube(plot, position, out _);

        Assert.That((put, removed), Is.EqualTo(((ItemMove?) ItemMove.Moved, true)));
        using var after = new Ms2Context(options);
        Assert.That(after.Item.AsNoTracking().Single(row => row.Id == late.Uid).OwnerId, Is.EqualTo(test.CharacterId));
        Assert.That(session.Item.Inventory.Get(late.Uid), Is.Not.Null, "in the bag");
    }

    // A model house applied to an unnamed home that holds cubes: its cubes, the old ones' return, the storage stacks,
    // the home's size and its name are stored together, or the home is as it was and still unnamed.
    [TestCase("stored")]
    [TestCase("refused")]
    [TestCase("not landed")]
    [TestCase("landed, answer lost")]
    [TestCase("away")]
    [TestCase("unknown")]
    public void AModelHouse_IsStoredWhole_OrNotAtAll(string commit) {
        const int count = 600, old = 3;
        Home home = session.Player.Value.Home;
        long homeRow = home.Indoor.Id;
        using (var context = new Ms2Context(options)) {
            Assume.That(context.UgcMap.Where(row => row.Id == homeRow).ExecuteUpdate(set => set.SetProperty(row => row.Name, "")), Is.EqualTo(1));
        }
        home.Indoor.ClearName();
        home.SetArea(10);
        home.SetHeight(4);
        long before = session.Item.Furnishing.AddCube(furniture[0].Id);
        using (GameStorage.Request db = test.Storage.Context()) {
            session.Item.Furnishing.Save(db);
            for (int i = 0; i < old; i++) {
                Assume.That(db.CreateCube(home.Indoor, new PlotCube(furniture[i]) { Position = new Vector3B(-i, -9, 1), Type = PlotCube.CubeType.Construction }), Is.Not.Null);
            }
        }
        var template = new ExportedUgcMapMetadata("1", new Vector3B(0, 0, 0), [11, 11, 6], Enumerable.Range(0, count)
            .Select(i => new ExportedUgcMapMetadata.Cube(furniture[i % Kinds].Id, new Vector3B(-(i % 11), -(i / 11 % 11), 1 + i / 121), 0, 0)).ToList());
        test.TakeSent();

        if (commit == "refused") {
            test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.UgcMapCube>().Any(entry => entry.State == EntityState.Deleted);
        } else if (commit is "away" or "unknown") {
            DatabaseRequest<Ms2Context>.CommitFault = after => {
                if (after == (commit == "unknown")) {
                    throw new InvalidOperationException("the database is away");
                }
            };
        } else if (commit != "stored") {
            ThrowOnCommit(commit != "not landed");
        }
        if (commit == "unknown") {
            session.MarkReadFault = () => throw new InvalidOperationException("the database is away");
        }
        double time = Time(() => session.Housing.InitNewHome("home", template));
        DatabaseRequest<Ms2Context>.CommitFault = null;
        session.MarkReadFault = null;
        test.FailSave = null;
        TestContext.Out.WriteLine($"{count} cubes, {commit}: {time:0} ms");

        using var read = new Ms2Context(options);
        var rows = read.UgcMapCube.AsNoTracking().Where(row => row.UgcMapId == homeRow).ToList();
        int stored = read.Item.AsNoTracking().Where(row => row.OwnerId == test.AccountId && row.ItemId >= FirstItem && row.ItemId < FirstItem + Kinds).Sum(row => row.Amount);
        string name = read.UgcMap.AsNoTracking().Single(row => row.Id == homeRow).Name;
        byte area = read.Home.AsNoTracking().Single(row => row.AccountId == test.AccountId).Area;
        bool whole = commit is "stored" or "landed, answer lost" or "unknown", known = commit != "unknown";
        bool made = whole && known;
        Assert.Multiple(() => {
            Assert.That(rows, Has.Count.EqualTo(whole ? count : old), "cubes in the home");
            Assert.That(stored, Is.EqualTo(whole ? 1 + old : 1), "pieces in storage's rows");
            Assert.That(name, Is.EqualTo(whole ? "home" : ""));
            Assert.That(area == 11, Is.EqualTo(whole));
            Assert.That((home.Indoor.Name, home.Area, home.Height), Is.EqualTo(made ? ("home", (byte) 11, (byte) 6) : ("", (byte) 10, (byte) 4)));
            Assert.That(session.Item.Furnishing.GetCube(before)?.Amount, Is.EqualTo(made ? 2 : 1));
            Assert.That(Enumerable.Range(1, Kinds - 1).Sum(i => session.Item.Furnishing.GetItem(furniture[i].Id)?.Amount ?? 0), Is.EqualTo(made ? old - 1 : 0));
            Assert.That(session.StoreUnknown, Is.EqualTo(!known));
        });
    }

    // Many cubes in one store while others store theirs: each cube comes back in its place with the id of its own row,
    // and its row holds what a cube stored alone has.
    [Test]
    public void StoredTogether_EachCubeHasTheIdOfItsRow() {
        const int homes = 4, rounds = 3;
        const int functionCube = 50420006;
        FunctionCubeMetadata function = Function(functionCube, ConfigurableCubeType.UGCPortal);
        long[] plots = MakePlots(homes + 1);
        List<PlotCube> cubes = FullHome().Cubes.Select((cube, i) => new PlotCube(furniture[i % Kinds], 0,
            i % 3 == 0 ? new UgcItemLook { Id = i + 1, FileName = $"file{i}", Name = $"it's \"{i}\" @p1; \\", AccountId = 5, Author = "author", Url = "a/b" } : null) {
            Position = cube.Position,
            Type = PlotCube.CubeType.Construction,
            Rotation = i % 4 * 90 + 0.1f,
            ExpiryTime = i % 5 == 0 ? 4_000_000_000 + i : 0,
            Interact = i % 7 == 0 ? new InteractCube($"4_{i}", function, null, null) : null,
        }).ToList();
        try {
            using var stop = new System.Threading.CancellationTokenSource();
            // One cube at a time beside them, by turns on a plot of its own and on the first home's, so single ids are
            // taken all along.
            Task<int> single = Task.Run(() => {
                int made = 0;
                using GameStorage.Request db = test.Storage.Context();
                while (!stop.IsCancellationRequested) {
                    made += db.CreateCube(new PlotInfo(plot.Metadata) { Id = plots[made % 2 == 0 ? homes : 0] }, new PlotCube(furniture[0]) { Type = PlotCube.CubeType.Construction }) != null ? 1 : 0;
                }
                return made;
            });
            Task<List<PlotCube>?[]>[] stores = Enumerable.Range(0, homes).Select(home => Task.Run(() => Enumerable.Range(0, rounds).Select(_ => {
                using GameStorage.Request db = test.Storage.Context();
                return db.CreateCubes(new PlotInfo(plot.Metadata) { Id = plots[home] }, cubes);
            }).ToArray())).ToArray();
            Assert.That(Task.WaitAll(stores, 60_000), Is.True);
            stop.Cancel();
            Assert.That(single.Result, Is.GreaterThan(1));

            PlotCube[] alone;
            using (GameStorage.Request db = test.Storage.Context()) {
                alone = cubes.Take(Kinds).Select(cube => db.CreateCube(new PlotInfo(plot.Metadata) { Id = plots[homes] }, cube)!).ToArray();
            }
            using var context = new Ms2Context(options);
            for (int home = 0; home < homes; home++) {
                long id = plots[home];
                Dictionary<long, string> rows = RowTexts(context, id);
                Assert.That(rows, Has.Count.EqualTo(rounds * cubes.Count + (home == 0 ? single.Result / 2 : 0)));
                foreach (List<PlotCube>? stored in stores[home].Result) {
                    Assert.That(stored, Is.Not.Null);
                    Assert.That(stored!.Select(cube => (cube.Position, cube.ItemId, cube.Rotation, cube.ExpiryTime, cube.Template?.Id, cube.Interact?.Id)),
                        Is.EqualTo(cubes.Select(cube => (cube.Position, cube.ItemId, cube.Rotation, cube.ExpiryTime, cube.Template?.Id, cube.Interact?.Id))));
                    Assert.That(stored.All(cube => rows[cube.Id].StartsWith($"{cube.Position.X},{cube.Position.Y},{cube.Position.Z},{cube.ItemId},")), Is.True);
                }
                Dictionary<long, string> aloneRows = RowTexts(context, plots[homes]);
                Assert.That(stores[home].Result[0]!.Take(Kinds).Select(cube => rows[cube.Id]), Is.EqualTo(alone.Select(cube => aloneRows[cube.Id])));
            }
        } finally {
            DeletePlots(plots);
        }
    }

    // The database refuses the rows (no such plot): none is stored, and what the transaction held before stays.
    [Test]
    public void NotStoredTogether_KeepsTheTransactionsRest() {
        long[] plots = MakePlots(1);
        try {
            List<PlotCube> cubes = FullHome().Cubes.Take(10).ToList();
            using (GameStorage.Request db = test.Storage.Context()) {
                db.BeginTransaction();
                Assert.That(db.CreateCubes(new PlotInfo(plot.Metadata) { Id = plots[0] }, cubes), Has.Count.EqualTo(10));
                Assert.That(db.CreateCubes(new PlotInfo(plot.Metadata) { Id = long.MaxValue }, cubes), Is.Null);
                Assert.That(db.Commit(), Is.True);
            }
            using var context = new Ms2Context(options);
            Assert.That(RowTexts(context, plots[0]), Has.Count.EqualTo(10));
        } finally {
            DeletePlots(plots);
        }
    }

    // A cell named twice: the rows cannot be told apart by their cell, and both are stored as before.
    [Test]
    public void StoredTogether_TwoOnOneCell() {
        long[] plots = MakePlots(1);
        try {
            List<PlotCube> cubes = FullHome().Cubes.Take(10).ToList();
            cubes[3].Position = cubes[7].Position;
            List<PlotCube>? stored;
            using (GameStorage.Request db = test.Storage.Context()) {
                stored = db.CreateCubes(new PlotInfo(plot.Metadata) { Id = plots[0] }, cubes);
            }
            using var context = new Ms2Context(options);
            Assert.That(stored!.Select(cube => cube.Id), Is.EquivalentTo(RowTexts(context, plots[0]).Keys));
            Assert.That(stored!.Select(cube => cube.ItemId), Is.EqualTo(cubes.Select(cube => cube.ItemId)));
        } finally {
            DeletePlots(plots);
        }
    }

    private long[] MakePlots(int count) {
        using var context = new Ms2Context(options);
        var rows = Enumerable.Range(0, count).Select(i => new Maple2.Database.Model.UgcMap { OwnerId = test.AccountId, MapId = 1, Number = 100 + i }).ToArray();
        context.UgcMap.AddRange(rows);
        context.SaveChanges();
        return rows.Select(row => row.Id).ToArray();
    }

    private void DeletePlots(long[] plots) {
        using var context = new Ms2Context(options);
        context.UgcMapCube.Where(row => plots.Contains(row.UgcMapId)).ExecuteDelete();
        context.UgcMap.Where(row => plots.Contains(row.Id)).ExecuteDelete();
    }

    // Each cube row of a plot as the database holds it, the look and the function as their stored text.
    private static Dictionary<long, string> RowTexts(Ms2Context context, long plotId) {
        return context.Database.SqlQuery<string>($"SELECT CONCAT(`Id`, ':', CONCAT_WS(',', `X`, `Y`, `Z`, `ItemId`, `Rotation`, `ExpiryTime`, IFNULL(`Template`, 'none'), IFNULL(`Interact`, 'none'))) AS `Value` FROM `ugcmap-cube` WHERE `UgcMapId` = {plotId}")
            .ToList().ToDictionary(row => long.Parse(row[..row.IndexOf(':')]), row => row[(row.IndexOf(':') + 1)..]);
    }

    // No commit reaches the database, together or one by one: nothing is bought, so no notice says it was.
    [Test]
    public void ACubeNotStored_IsNotToldAsBought() {
        var layout = new HomeLayout(1, "layout", Area, Layers, DateTimeOffset.UtcNow, FullHome().Cubes.Take(3).ToList());
        int commits = 0;
        test.TakeSent();
        DatabaseRequest<Ms2Context>.CommitFault = after => {
            if (!after) {
                commits++;
                throw new InvalidOperationException("the database is away");
            }
        };
        session.Housing.ApplyLayout(plot, layout, isBlueprint: true);
        DatabaseRequest<Ms2Context>.CommitFault = null;

        Assert.Multiple(() => {
            Assert.That(commits, Is.GreaterThanOrEqualTo(4), "all three together, then each");
            Assert.That(PurchaseNotices(), Is.Zero);
            Assert.That(plot.Cubes, Is.Empty);
            Assert.That(Rows(), Is.EqualTo((0, 0)));
            Assert.That(session.Currency.Meso, Is.EqualTo(1_000_000));
        });
    }

    private const int Price = 10;

    // The wallet in memory and in the database.
    private (long Meso, long Row) Wallet() => (session.Currency.Meso, test.StoredMeso());

    private bool Buy(Vector3B cell, out PlotCube? placed) =>
        session.Housing.TryPlaceCube(new PlotCube(furniture[0], 0) { Type = PlotCube.CubeType.Construction }, plot, furniture[0], cell, 0, out placed, byPlayer: true);

    // A bought cube, its storage stack and its price are one store: all of it, or nothing and the price is back.
    [TestCase("stored")]
    [TestCase("cube refused")]
    [TestCase("stack refused")]
    [TestCase("not landed")]
    [TestCase("landed, answer lost")]
    public void ABoughtCube_IsStoredWithItsPrice(string how) {
        Assume.That(session.SavePurchase(), Is.True);
        var cell = new Vector3B(-1, -1, 1);
        int commits = 0;
        switch (how) {
            case "stored":
                DatabaseRequest<Ms2Context>.CommitFault = after => commits += after ? 1 : 0;
                break;
            case "cube refused":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.UgcMapCube>().Any(entry => entry.State == EntityState.Added);
                break;
            case "stack refused":
                test.FailSave = TestGameSession.NewItem(furniture[0].Id);
                break;
            default:
                ThrowOnCommit(how != "not landed");
                break;
        }
        test.TakeSent();

        bool bought = Buy(cell, out PlotCube? placed);
        test.FailSave = null;
        DatabaseRequest<Ms2Context>.CommitFault = null;

        bool made = how is "stored" or "landed, answer lost";
        long left = 1_000_000 - (made ? Price : 0);
        int notices = PurchaseNotices();
        Assert.Multiple(() => {
            Assert.That(bought, Is.EqualTo(made));
            Assert.That(placed != null, Is.EqualTo(made));
            Assert.That(plot.Cubes.ContainsKey(cell), Is.EqualTo(made));
            Assert.That(notices, Is.EqualTo(made ? 1 : 0));
            Assert.That(Wallet(), Is.EqualTo((left, left)));
            Assert.That(Rows(), Is.EqualTo((made ? 1 : 0, 0)));
            Assert.That(session.Item.Furnishing.GetItem(furniture[0].Id)?.Amount ?? 0, Is.Zero);
            Assert.That(session.StoreUnknown, Is.False);
            if (how == "stored") {
                Assert.That(commits, Is.EqualTo(1), "one store");
            }
        });

        Assert.That(Task.Run(() => Free(plot.EditLock) && Free(session.Item)).Result, Is.True, "nothing is left locked");
    }

    private (long Meso, long Row) Budget() {
        using var context = new Ms2Context(options);
        return (session.Player.Value.Home.BuildMeso, context.Home.Find(test.AccountId)!.BuildMeso);
    }

    // The mesos put into the build budget, or taken out of it, and the wallet are one store.
    [Test]
    public void TheBuildBudget_IsStoredWithTheWallet([Values(1500L, 200L)] long budget, [Values("stored", "refused", "not landed", "landed, answer lost")] string how) {
        session.Housing.SetBuildBudget(1000, 0);
        Assume.That((Budget(), Wallet()), Is.EqualTo(((1000L, 1000L), (999_000L, 999_000L))));
        switch (how) {
            case "refused":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Home>().Any(entry => entry.State == EntityState.Modified);
                break;
            case "not landed" or "landed, answer lost":
                ThrowOnCommit(how != "not landed");
                break;
        }
        session.Housing.SetBuildBudget(budget, 0);
        test.FailSave = null;
        DatabaseRequest<Ms2Context>.CommitFault = null;

        long now = how is "stored" or "landed, answer lost" ? budget : 1000;
        Assert.That((Budget(), Wallet()), Is.EqualTo(((now, now), (1_000_000 - now, 1_000_000 - now))));
        Assert.That(session.SavePurchase(), Is.True);
        Assert.That((Budget(), Wallet()), Is.EqualTo(((now, now), (1_000_000 - now, 1_000_000 - now))), "the next save changes nothing");
    }

    private static bool Free(object gate) {
        if (!Monitor.TryEnter(gate)) {
            return false;
        }
        Monitor.Exit(gate);
        return true;
    }

    // Does something once, when the next store writes its first rows: after the checks and the payment.
    private void Meanwhile(Action action) => test.FailSave = _ => {
        test.FailSave = null;
        action();
        return false;
    };

    // Another instance of the plot builds on the cell while the cube is paid: the place finds it taken as the database
    // is now, and the price is back.
    [Test]
    public void ABoughtCube_FindsItsCellTakenMeanwhile() {
        Assume.That(session.SavePurchase(), Is.True);
        var cell = new Vector3B(-1, -1, 1);
        Meanwhile(() => {
            using GameStorage.Request other = test.Storage.Context();
            other.BeginTransaction();
            Assert.That(other.CellsFree(plot, [cell]), Is.True);
            Assert.That(other.CreateCube(plot, new PlotCube(furniture[1], 0) { Position = cell, Type = PlotCube.CubeType.Construction }), Is.Not.Null);
            Assert.That(other.Commit(), Is.True);
        });

        bool bought = Buy(cell, out _);

        Assert.Multiple(() => {
            Assert.That(bought, Is.False);
            Assert.That(plot.Cubes, Is.Empty);
            Assert.That(Rows(), Is.EqualTo((1, 0)), "the other's cube");
            Assert.That(Wallet(), Is.EqualTo((1_000_000, 1_000_000)));
        });
    }

    // A layout with bought cubes is stored together with their prices; when a build helper edits the plot while they
    // are paid it goes one by one. Each cube is there and paid once, in the database as in memory.
    [Test]
    public void ALayoutWithBoughtCubes_IsPaidOnce([Values] bool edited) {
        const int count = 5;
        Assume.That(session.SavePurchase(), Is.True);
        int commits = 0;
        if (edited) {
            Meanwhile(() => plot.MarkCubesChanged());
        }
        DatabaseRequest<Ms2Context>.CommitFault = after => commits += after ? 1 : 0;
        test.TakeSent();

        session.Housing.ApplyLayout(plot, new HomeLayout(1, "layout", Area, Layers, DateTimeOffset.UtcNow, FullHome().Cubes.Take(count).ToList()), isBlueprint: true);
        DatabaseRequest<Ms2Context>.CommitFault = null;

        const long left = 1_000_000 - count * Price;
        int notices = PurchaseNotices();
        TestContext.Out.WriteLine($"{count} bought cubes, edited {edited}: {commits} commits");
        Assert.Multiple(() => {
            Assert.That(plot.Cubes, Has.Count.EqualTo(count));
            Assert.That(notices, Is.EqualTo(count));
            Assert.That(Rows(), Is.EqualTo((count, 0)));
            Assert.That(Wallet(), Is.EqualTo((left, left)));
        });
    }

    // A lost connection can leave the commit still at work in the database. The question whether it landed waits for
    // it, and one that waited too long has no answer.
    [Test]
    public void TheRowIsAskedFor_OnceItsTransactionEnded([Values] bool kept) {
        PlotCube cube;
        Task<bool> stored;
        Task<Plot?> read;
        using (GameStorage.Request store = test.Storage.Context()) {
            store.BeginTransaction();
            cube = store.CreateCube(plot, new PlotCube(furniture[0], 0) { Position = new Vector3B(-1, -1, 1), Type = PlotCube.CubeType.Construction })!;
            using (GameStorage.Request tooShort = test.Storage.Context()) {
                Assert.That(() => tooShort.CubeStored(cube.Id, 1), Throws.Exception);
            }

            stored = Task.Run(() => {
                using GameStorage.Request db = test.Storage.Context();
                return db.CubeStored(cube.Id, 20);
            });
            read = Task.Run(() => {
                using GameStorage.Request db = test.Storage.Context();
                return db.ReadPlotAgain(plot.Id, 20);
            });
            Assert.That(Task.WaitAny([stored, read], TimeSpan.FromSeconds(1)), Is.EqualTo(-1), "both wait");
            if (kept) {
                Assert.That(store.Commit(), Is.True);
            }
        }

        Assert.That(Task.WaitAll([stored, read], TimeSpan.FromSeconds(20)), Is.True);
        Assert.That(stored.Result, Is.EqualTo(kept));
        Assert.That(read.Result!.Cubes, Has.Count.EqualTo(kept ? 1 : 0));
    }

    // A layout slot whose commit throws holds the new layout when it landed and the old one when it did not, in memory
    // as in the database.
    [Test]
    public void TheCommitOfALayoutSlotThrows_TheSlotIsTheStoredOne([Values] bool afterItLanded) {
        void Save(string name) => handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(46);
            writer.WriteInt(2);
            writer.WriteUnicodeString(name);
        }));
        Save("first");
        long first = session.Player.Value.Home.Layouts.Single().Uid;

        ThrowOnCommit(afterItLanded);
        Save("second");

        HomeLayout slot = session.Player.Value.Home.Layouts.Single();
        Assert.That(DatabaseRequest<Ms2Context>.CommitFault, Is.Null, "the commit threw");
        Assert.That(slot.Name, Is.EqualTo(afterItLanded ? "second" : "first"));
        Assert.That(session.StoreUnknown, Is.False);
        using var context = new Ms2Context(options);
        Assert.That(context.HomeLayout.Any(row => row.Uid == slot.Uid), Is.True);
        Assert.That(context.HomeLayout.Any(row => row.Uid == first), Is.EqualTo(!afterItLanded));
        Assert.That(context.Home.AsNoTracking().Single(row => row.AccountId == test.AccountId).Layouts, Is.EqualTo(new[] { slot.Uid }));
    }

    // Two instances of the home build on one cell at once: the second place waits for the first one's transaction and
    // then finds the cell taken. Another cell of the home stays free.
    [Test]
    public void TwoPlacesOnOneCell_TheSecondFindsItTaken() {
        var cell = new Vector3B(-1, -1, 1);
        PlotCube Cube() => new(furniture[0], 0) { Position = cell, Type = PlotCube.CubeType.Construction };
        using GameStorage.Request first = test.Storage.Context();
        first.BeginTransaction();
        bool? firstFree = first.CellsFree(plot, [cell]);

        Task<bool?> second = Task.Run(() => {
            using GameStorage.Request db = test.Storage.Context();
            db.BeginTransaction();
            return db.CellsFree(plot, [cell]);
        });
        bool waited = !second.Wait(TimeSpan.FromSeconds(1));
        PlotCube? placed = first.CreateCube(plot, Cube());
        bool stored = first.Commit();
        bool? secondFree = second.Wait(TimeSpan.FromSeconds(20)) ? second.Result : null;

        using GameStorage.Request other = test.Storage.Context();
        other.BeginTransaction();
        Assert.Multiple(() => {
            Assert.That(firstFree, Is.True);
            Assert.That(waited, Is.True);
            Assert.That(placed, Is.Not.Null);
            Assert.That(stored, Is.True);
            Assert.That(secondFree, Is.False);
            Assert.That(other.CellsFree(plot, [new Vector3B(-2, -1, 1), new Vector3B(-3, -1, 1)]), Is.True);
            Assert.That(other.CellsFree(plot, [new Vector3B(-2, -1, 1), cell]), Is.False);
        });
    }
}
