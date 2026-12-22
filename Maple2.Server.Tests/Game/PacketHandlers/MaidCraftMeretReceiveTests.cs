using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using LuaPort = Maple2.Server.Game.LuaFunctions.Lua;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// MaidCraftItem 7 (CManufactureManager::SendRequest7): a maid craft received at once, ready or not, for the merets of
// the client's Lua calcManufactureCompleteByMerat of the seconds left. The answer is MaidCraftItem 7 with the receive
// result; the merets are taken only once the craft is cleared and the whole product is in the bag. The ids are made up.
[NonParallelizable]
public class MaidCraftMeretReceiveTests {
    private const int RecipeId = 4101;
    private const int Product = 20000101;
    private const int Filler = 20000102;
    private const int Meso = 90000001;
    private const int MaidCube = 50400001;
    private const int Material = 20000103;
    private long MaidUid;
    private Item materialRow = null!;
    private Plot plot = null!;

    private TestGameSession test = null!;
    private GameSession session => test.Session;

    private void Login(bool fullBag = false, int slotMax = 100, int product = Product, int materials = 0, int workbench = 0, DbContextOptions? options = null) {
        test = new TestGameSession(options);
        test.Register(TestGameSession.Metadata(Product, slotMax: slotMax));
        test.Register(TestGameSession.Metadata(MaidCube));
        test.Register(TestGameSession.Metadata(Meso));
        if (fullBag) {
            test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { bagSlotTabMiscCount = [1, 0] });
            test.Store(TestGameSession.Metadata(Filler));
        }
        if (materials > 0) {
            materialRow = test.Store(TestGameSession.Metadata(Material, type: 4, slotMax: 99), amount: materials);
        }
        test.Start();
        plot = test.EnterHome();
        test.SetTable(new MaidTable(new Dictionary<int, MaidTable.Entry>(), new Dictionary<int, int> { [1] = 1000, [2] = 1000 }, new Dictionary<int, MaidTable.Recipe> {
            [RecipeId] = new MaidTable.Recipe(RecipeId, [new MaidTable.Ingredient(Material, ItemTag.None, 3)], workbench, [300, 200, 100], 50, 5, product, 2, 1),
        }, new Dictionary<int, IReadOnlyList<MaidTable.RecipeLevel>> {
            [3] = [new MaidTable.RecipeLevel(RecipeId, 1)],
        }));
        test.TakeSent();
    }

    // A maid of the session's account placed in its home, its craft (recipe 0: none) stored with it.
    private Maid Place(int recipeId, long start, int duration) {
        Maid maid;
        using (GameStorage.Request db = test.Storage.Context()) {
            session.ItemMetadata.TryGet(MaidCube, out ItemMetadata? cubeMetadata);
            PlotCube? cube = db.CreateCube(plot, new PlotCube(cubeMetadata!) { Type = PlotCube.CubeType.Construction });
            Assert.That(cube, Is.Not.Null);
            MaidUid = cube!.Id;
            maid = db.CreateMaid(new Maid {
                Uid = MaidUid, OwnerId = session.AccountId, ItemId = MaidCube, MaidId = 3, CreationTime = 1700000000,
                ExpiryTime = DateTime.UtcNow.ToEpochSeconds() + 86400, Profile = new MaidProfile { Name = "n" },
            })!;
        }
        Assert.That(maid, Is.Not.Null);
        FieldManager field = session.Field!;
        if (recipeId != 0) {
            Assert.That(field.SetMaidCraft(maid, recipeId, start, duration), Is.True);
        }
        Type slotType = typeof(FieldManager).GetNestedType("MaidSlot", BindingFlags.NonPublic)!;
        object slot = Activator.CreateInstance(slotType, maid)!;
        object maids = typeof(FieldManager).GetField("maids", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(field)!;
        maids.GetType().GetMethod("TryAdd")!.Invoke(maids, [maid.Uid, slot]);
        return maid;
    }

    private List<byte[]> Send(byte mode = 7) {
        new MaidCraftItemHandler { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata }
            .Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(mode);
                writer.WriteLong(MaidUid);
            }));
        test.RunFieldQueue();
        return test.TakeSent();
    }

    private List<byte[]> Start(byte mode = 4) {
        new MaidCraftItemHandler { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata }
            .Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(mode);
                writer.WriteInt(RecipeId);
                writer.WriteLong(MaidUid);
            }));
        test.RunFieldQueue();
        return test.TakeSent();
    }

    // A save of the account's row (the session's currency save) fails; other saves (the maid's craft) go through.
    private void FailCurrencySave() {
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Account>().Any(entry => entry.State == EntityState.Modified);
    }

    private static List<string> Crafts(List<byte[]> sent) {
        return sent.Where(p => TestGameSession.Op(p) == SendOp.MaidCraftItem).Select(Convert.ToHexString).ToList();
    }

    private (int RecipeId, long StartTime, int Duration)? Stored() {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetMaidCraft(MaidUid);
    }

    private int Held(int itemId) => session.Item.Inventory.Filter(item => item.Id == itemId).Sum(item => item.Amount);

    [TestCase(-5, 0, 0)]
    [TestCase(0, 0, 0)]
    [TestCase(1, 1, 1)]
    [TestCase(119, 1, 6)]
    [TestCase(120, 2, 7)]
    [TestCase(3599, 26, 154)]
    [TestCase(3600, 27, 157)]
    [TestCase(7199, 48, 286)]
    [TestCase(7200, 49, 289)]
    [TestCase(10799, 67, 398)]
    [TestCase(10800, 68, 403)]
    [TestCase(28799, 145, 870)]
    [TestCase(28800, 146, 871)]
    [TestCase(86400, 357, 2138)]
    public void TheCostIsTheClientLuaOfTheSecondsLeft(long seconds, long cost, long costCn) {
        string locale = LuaPort.Locale;
        try {
            LuaPort.Locale = "KR";
            long other = LuaPort.CalcManufactureCompleteByMerat(seconds);
            LuaPort.Locale = "CN";
            long cn = LuaPort.CalcManufactureCompleteByMerat(seconds);
            Assert.Multiple(() => {
                Assert.That(Math.Max(0, other), Is.EqualTo(cost));
                Assert.That(Math.Max(0, cn), Is.EqualTo(costCn));
            });
        } finally {
            LuaPort.Locale = locale;
        }
    }

    [Test]
    public void ACraftNotReadyIsReceivedForItsCost() {
        Login();
        Place(RecipeId, DateTime.UtcNow.ToEpochSeconds(), 3700);
        session.Currency.Meret = 100;
        test.TakeSent();

        List<byte[]> sent = Send();

        Assert.Multiple(() => {
            // 3700 or 3699 seconds left: 26 + 101/120 * 0.72 rounded up.
            Assert.That(session.Currency.Meret, Is.EqualTo(100 - 27));
            Assert.That(Held(Product), Is.EqualTo(2));
            Assert.That(Stored(), Is.EqualTo((0, 0L, 0)));
            Assert.That(Crafts(sent).Take(2), Is.EqualTo(new[] {
                Convert.ToHexString(MaidCraftItemPacket.Remove(MaidUid).ToArray()),
                Convert.ToHexString(MaidCraftItemPacket.MeretReceiveResult(2).ToArray()),
            }));
            Assert.That(Crafts(sent), Has.Count.EqualTo(3));
            Assert.That(sent.Select(TestGameSession.Op), Does.Contain(SendOp.Meret));
        });
    }

    [Test]
    public void AReadyCraftCostsNothing() {
        Login();
        Place(RecipeId, DateTime.UtcNow.ToEpochSeconds() - 5000, 300);
        session.Currency.Meret = 10;

        List<byte[]> sent = Send();

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(10));
            Assert.That(Held(Product), Is.EqualTo(2));
            Assert.That(Crafts(sent), Does.Contain(Convert.ToHexString(MaidCraftItemPacket.MeretReceiveResult(2).ToArray())));
        });
    }

    [Test]
    public void TooFewMeretsTakeNothingAndTheCraftStays() {
        Login();
        long start = DateTime.UtcNow.ToEpochSeconds();
        Place(RecipeId, start, 3700);
        session.Currency.Meret = 26;
        test.TakeSent();

        List<byte[]> sent = Send();

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(26));
            Assert.That(Held(Product), Is.EqualTo(0));
            Assert.That(Stored(), Is.EqualTo((RecipeId, start, 3700)));
            Assert.That(Crafts(sent), Is.Empty);
            Assert.That(sent.Select(TestGameSession.Op), Does.Contain(SendOp.Notice));
        });
    }

    [Test]
    public void NoCraftAnswersNoRecord() {
        Login();
        Place(0, 0, 0);
        session.Currency.Meret = 100;
        test.TakeSent();

        List<byte[]> sent = Send();

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(100));
            Assert.That(Crafts(sent), Is.EqualTo(new[] { Convert.ToHexString(MaidCraftItemPacket.MeretReceiveResult(7).ToArray()) }));
        });
    }

    [Test]
    public void AFullBagTakesNothingAndTheCraftStays() {
        Login(fullBag: true);
        long start = DateTime.UtcNow.ToEpochSeconds();
        Place(RecipeId, start, 3700);
        session.Currency.Meret = 100;
        test.TakeSent();

        List<byte[]> sent = Send();

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(100));
            Assert.That(Held(Product), Is.EqualTo(0));
            Assert.That(Stored(), Is.EqualTo((RecipeId, start, 3700)));
            Assert.That(Crafts(sent), Is.Empty);
            Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] { BagFull }));
        });
    }

    private static string BagFull => Convert.ToHexString(ItemInventoryPacket.Error(ItemInventoryError.s_err_inventory).ToArray());

    // The plain receive (mode 6) of a ready craft into a full bag: the client has shown the maid's receive line on
    // sending, so the bag-full notice is the answer; the craft stays.
    [Test]
    public void AReadyCraftIntoAFullBagIsAnsweredWithTheBagNotice() {
        Login(fullBag: true);
        long start = DateTime.UtcNow.ToEpochSeconds() - 4000;
        Place(RecipeId, start, 3700);
        test.TakeSent();

        List<byte[]> sent = Send(6);

        Assert.Multiple(() => {
            Assert.That(Held(Product), Is.EqualTo(0));
            Assert.That(Stored(), Is.EqualTo((RecipeId, start, 3700)));
            Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] { BagFull }));
        });
    }

    // A currency product is added without a bag row, and follows the same order: the merets are taken, the mesos given.
    [Test]
    public void ACurrencyProductIsChargedAndGiven() {
        Login(product: Meso);
        Place(RecipeId, DateTime.UtcNow.ToEpochSeconds(), 3700);
        session.Currency.Meret = 100;
        long mesos = session.Currency.Meso;
        test.TakeSent();

        List<byte[]> sent = Send();

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(100 - 27));
            Assert.That(session.Currency.Meso, Is.EqualTo(mesos + 2));
            Assert.That(Stored(), Is.EqualTo((0, 0L, 0)));
            Assert.That(Crafts(sent), Does.Contain(Convert.ToHexString(MaidCraftItemPacket.MeretReceiveResult(2).ToArray())));
        });
    }

    [Test]
    public void ACurrencyProductIsNotGivenWithTooFewMerets() {
        Login(product: Meso);
        long start = DateTime.UtcNow.ToEpochSeconds();
        Place(RecipeId, start, 3700);
        session.Currency.Meret = 26;
        long mesos = session.Currency.Meso;
        test.TakeSent();

        List<byte[]> sent = Send();

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(26));
            Assert.That(session.Currency.Meso, Is.EqualTo(mesos));
            Assert.That(Stored(), Is.EqualTo((RecipeId, start, 3700)));
            Assert.That(Crafts(sent), Is.Empty);
        });
    }

    // The craft is stored with the ingredients' rows as the take leaves them, in one transaction: the stack is lowered
    // in storage at once, not at the next session save.
    [Test]
    public void AStartedCraftStoresItsIngredientsAtOnce() {
        Login(materials: 5);
        Place(0, 0, 0);

        List<byte[]> sent = Start();

        Assert.Multiple(() => {
            Assert.That(test.Errors, Is.Empty);
            Assert.That(Crafts(sent), Does.Contain(Convert.ToHexString(MaidCraftItemPacket.CraftResult(MaidRules.CraftStarted).ToArray())));
            Assert.That(Stored()!.Value.RecipeId, Is.EqualTo(RecipeId));
            Assert.That(test.Row(materialRow.Uid)!.Amount, Is.EqualTo(2));
            Assert.That(Held(Material), Is.EqualTo(2));
        });
    }

    // Too few ingredients for the recipe's 3: CraftNotEnough, and nothing is taken or stored.
    [Test]
    public void TooFewIngredientsStartNothing() {
        Login(materials: 2);
        Place(0, 0, 0);

        List<byte[]> sent = Start();

        Assert.Multiple(() => {
            Assert.That(Crafts(sent), Is.EqualTo(new[] { Convert.ToHexString(MaidCraftItemPacket.CraftResult(MaidRules.CraftNotEnough).ToArray()) }));
            Assert.That(Stored()?.RecipeId ?? 0, Is.EqualTo(0));
            Assert.That(Held(Material), Is.EqualTo(2));
        });
    }

    // A recipe needing a workbench (the cube's icon code) the owner has not placed: CraftNotEnough, nothing taken.
    [Test]
    public void AMissingWorkbenchStartsNothing() {
        Login(materials: 5, workbench: 7);
        Place(0, 0, 0);

        List<byte[]> sent = Start();

        Assert.Multiple(() => {
            Assert.That(Crafts(sent), Is.EqualTo(new[] { Convert.ToHexString(MaidCraftItemPacket.CraftResult(MaidRules.CraftNotEnough).ToArray()) }));
            Assert.That(Held(Material), Is.EqualTo(5));
        });
    }

    // A maid whose contract ran out: CraftExpired, nothing taken.
    [Test]
    public void AnExpiredContractStartsNothing() {
        Login(materials: 5);
        Maid maid = Place(0, 0, 0);
        maid.ExpiryTime = DateTime.UtcNow.ToEpochSeconds() - 60;

        List<byte[]> sent = Start();

        Assert.Multiple(() => {
            Assert.That(Crafts(sent), Is.EqualTo(new[] { Convert.ToHexString(MaidCraftItemPacket.CraftResult(MaidRules.CraftExpired).ToArray()) }));
            Assert.That(Held(Material), Is.EqualTo(5));
        });
    }

    // Mode 5, the debug craft, is for AdminPermissions.Debug: it starts with no ingredient and takes nothing, and is
    // answered as mode 4; without the permission it is not answered.
    [TestCase(true)]
    [TestCase(false)]
    public void TheDebugCraftNeedsDebugAndTakesNothing(bool debug) {
        Login();
        if (debug) {
            session.Player.AdminPermissions = AdminPermissions.Debug;
        }
        Place(0, 0, 0);

        List<byte[]> sent = Start(mode: 5);

        Assert.That(Crafts(sent), debug
            ? Does.Contain(Convert.ToHexString(MaidCraftItemPacket.CraftResult(MaidRules.CraftStarted).ToArray()))
            : Is.Empty);
        Assert.That(Stored()?.RecipeId ?? 0, Is.EqualTo(debug ? RecipeId : 0));
    }

    // A craft another channel stored first refuses the transaction: no ingredient is taken, in storage or the bag.
    [Test]
    public void ACraftStoredElsewhereTakesNoIngredient() {
        Login(materials: 5);
        Place(0, 0, 0);
        long start = DateTime.UtcNow.ToEpochSeconds();
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SetMaidCraft(MaidUid, 0, 0, RecipeId, start, 300), Is.True);
        }

        Start();

        Assert.Multiple(() => {
            Assert.That(Stored(), Is.EqualTo((RecipeId, start, 300)));
            Assert.That(test.Row(materialRow.Uid)!.Amount, Is.EqualTo(5));
            Assert.That(Held(Material), Is.EqualTo(5));
        });
    }

    [Test]
    public void AFailedStartSaveTakesNothing() {
        Login(materials: 5);
        Place(0, 0, 0);
        test.FailSave = _ => true;

        List<byte[]> sent = Start();
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(Crafts(sent), Does.Contain(Convert.ToHexString(MaidCraftItemPacket.CraftResult(MaidRules.CraftNotEnough).ToArray())));
            Assert.That(Stored(), Is.EqualTo((0, 0L, 0)));
            Assert.That(test.Row(materialRow.Uid)!.Amount, Is.EqualTo(5));
            Assert.That(Held(Material), Is.EqualTo(5));
        });
    }

    // The merets taken and the craft cleared are stored in one transaction before the product is given; a save that
    // fails gives the merets back, keeps the craft, gives nothing and sends the craft as stored.
    [Test]
    public void AFailedMeretSaveReturnsTheMeretsAndKeepsTheCraft() {
        Login();
        long start = DateTime.UtcNow.ToEpochSeconds();
        Maid maid = Place(RecipeId, start, 3700);
        session.Currency.Meret = 100;
        test.TakeSent();
        FailCurrencySave();

        List<byte[]> sent = Send();
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(100));
            Assert.That(Held(Product), Is.EqualTo(0));
            Assert.That(Stored(), Is.EqualTo((RecipeId, start, 3700)));
            Assert.That((maid.CraftRecipeId, maid.CraftStartTime, maid.CraftDuration), Is.EqualTo((RecipeId, start, 3700)));
            Assert.That(Crafts(sent), Is.EqualTo(new[] { Convert.ToHexString(MaidCraftItemPacket.Add(maid).ToArray()) }));
        });
    }

    // A craft another channel received first refuses the transaction: the merets come back, nothing is given and the
    // client gets the craft's removal and no record.
    [Test]
    public void ACraftReceivedElsewhereTakesNoMerets() {
        Login();
        long start = DateTime.UtcNow.ToEpochSeconds();
        Place(RecipeId, start, 3700);
        session.Currency.Meret = 100;
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SetMaidCraft(MaidUid, RecipeId, start, 0, 0, 0), Is.True);
        }
        test.TakeSent();

        List<byte[]> sent = Send();

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(100));
            Assert.That(Held(Product), Is.EqualTo(0));
            Assert.That(Stored(), Is.EqualTo((0, 0L, 0)));
            Assert.That(Crafts(sent), Is.EqualTo(new[] {
                Convert.ToHexString(MaidCraftItemPacket.Remove(MaidUid).ToArray()),
                Convert.ToHexString(MaidCraftItemPacket.MeretReceiveResult(MaidRules.CraftNoRecord).ToArray()),
            }));
        });
    }

    [Test]
    public void TheMeretsTakenAreStoredBeforeTheProduct() {
        Login();
        Place(RecipeId, DateTime.UtcNow.ToEpochSeconds(), 3700);
        session.Currency.Meret = 100;
        test.TakeSent();

        Send();

        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Assert.That(context.Account.AsNoTracking().Single(account => account.Id == session.AccountId).Currency.Meret, Is.EqualTo(100 - 27));
    }

    [Test]
    public void TheMode7AnswerIsTheReceiveResultUnderMode7() {
        Assert.Multiple(() => {
            Assert.That(MaidCraftItemPacket.MeretReceiveResult(2).ToArray().Skip(2), Is.EqualTo(new byte[] { 7, 2, 0, 0, 0 }));
            Assert.That(MaidCraftItemPacket.ReceiveResult(2).ToArray().Skip(2), Is.EqualTo(new byte[] { 6, 2, 0, 0, 0 }));
        });
    }

    // The product's row cannot be written: the craft and the merets stay, and the next receive gives the product once.
    // 6: the plain receive of a ready craft; 7: for merets. Before, the craft was cleared and stored first, and its
    // way back was three more saves.
    [TestCase(6)]
    [TestCase(7)]
    public void AProductThatIsNotStoredKeepsTheCraft(byte mode) {
        Login();
        long start = DateTime.UtcNow.ToEpochSeconds() - (mode == 6 ? 4000 : 0);
        Place(RecipeId, start, 3700);
        session.Currency.Meret = 100;
        test.TakeSent();
        var cleared = false;
        test.FailSave = context => {
            cleared |= Stored() == (0, 0L, 0);
            return TestGameSession.NewItem(Product)(context);
        };

        Send(mode);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(cleared, Is.False, "the craft is not cleared before the product is stored");
            Assert.That(session.Currency.Meret, Is.EqualTo(100));
            Assert.That(Held(Product), Is.EqualTo(0));
            Assert.That(Stored(), Is.EqualTo((RecipeId, start, 3700)));
        });

        Send(mode);
        List<byte[]> repeated = Send(mode);

        Assert.Multiple(() => {
            Assert.That(Held(Product), Is.EqualTo(2));
            Assert.That(Stored(), Is.EqualTo((0, 0L, 0)));
            Assert.That(Crafts(repeated), Has.Count.EqualTo(1), "one refusal, nothing removed or given");
        });
    }

    private (int Level, int Exp, int Mood) StoredMaid() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Maple2.Database.Model.Maid row = context.Maid.AsNoTracking().Single(maid => maid.Id == MaidUid);
        return (row.Level, row.Exp, row.Mood);
    }

    // The closeness and mood a craft gives the maid are stored with its product: when their row cannot be written
    // nothing is received, and the next receive gives everything once. Before, they were a write of their own after the
    // product, and were lost when it failed. Storage is checked whole on a real database only (MS2_TEST_GAME_DB): the
    // in-memory store has no rollback.
    [TestCase(false)]
    [TestCase(true)]
    public void AMaidThatIsNotStoredKeepsTheCraft(bool mySql) {
        DbContextOptions? options = null;
        if (mySql) {
            string? connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
            if (connection == null) {
                Assert.Ignore("a craft's rollback needs a real database: set MS2_TEST_GAME_DB");
            }
            options = new DbContextOptionsBuilder().UseMySql(connection, ServerVersion.AutoDetect(connection)).Options;
        }
        Login(options: options);
        if (mySql) {
            // The home's row, which its cubes' rows name.
            using var context = new Maple2.Database.Context.Ms2Context(test.Options);
            var home = new Maple2.Database.Model.UgcMap { OwnerId = test.AccountId, MapId = plot.MapId, Indoor = true, Number = plot.Number };
            context.UgcMap.Add(home);
            context.SaveChanges();
            plot.Id = home.Id;
        }
        using IDisposable held = GameStorage.HoldOwners(test.AccountId, test.CharacterId);
        long start = DateTime.UtcNow.ToEpochSeconds();
        Maid maid = Place(RecipeId, start, 3700);
        session.Currency.Meret = 100;
        Assume.That(session.SavePurchase(), Is.True, "the wallet stored before the receive");
        (int Level, int Exp, int Mood) before = (maid.Level, maid.Exp, maid.Mood);
        test.TakeSent();
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Maid>()
            .Any(entry => entry.State == EntityState.Modified && entry.Property(row => row.Mood).IsModified);

        Send();
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(100));
            Assert.That(Held(Product), Is.EqualTo(0));
            Assert.That((maid.Level, maid.Exp, maid.Mood), Is.EqualTo(before));
            Assert.That(StoredMaid(), Is.EqualTo(before));
        });
        if (!mySql) {
            return;
        }
        Assert.Multiple(() => {
            Assert.That(test.StoredMeret(), Is.EqualTo(100));
            Assert.That(Stored(), Is.EqualTo((RecipeId, start, 3700)));
            Assert.That((maid.CraftRecipeId, maid.CraftStartTime, maid.CraftDuration), Is.EqualTo((RecipeId, start, 3700)));
            Assert.That(ProductRows(), Is.EqualTo(0));
        });

        Send();
        Send();

        Assert.Multiple(() => {
            Assert.That(test.StoredMeret(), Is.EqualTo(100 - 27));
            Assert.That(Stored(), Is.EqualTo((0, 0L, 0)));
            Assert.That(ProductRows(), Is.EqualTo(2));
            Assert.That(StoredMaid(), Is.EqualTo((maid.Level, maid.Exp, maid.Mood)));
            Assert.That(maid.Exp - before.Exp, Is.EqualTo(50));
            Assert.That(maid.Mood - before.Mood, Is.EqualTo(5));
        });
    }

    private int ProductRows() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Item.AsNoTracking().Where(row => row.ItemId == Product && row.OwnerId == test.CharacterId).Sum(row => row.Amount);
    }
}
