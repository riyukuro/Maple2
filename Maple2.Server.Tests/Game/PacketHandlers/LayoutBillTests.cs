using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The bill for a saved layout (RequestCube 35, answered with ResponseCube 0x24) or a blueprint lists only the money
// types that cost something. The client opens its bill only for a bill with entries and applies a bill of none at
// once (uiugccubebilldialog.cpp:248, :297), so a layout whose cubes are all in storage must send no entries; it sent
// a meso and a meret entry of 0, and the client showed a bill of nothing to pay. The item ids are made up.
public class LayoutBillTests {
    private const int MesoCube = 50200921, MeretCube = 50200922, NotSoldCube = 50200923, FlatCube = 50200924, PortalCube = 50200925;
    private TestGameSession test = null!;

    private static ItemMetadata Furnishing(int id) => TestGameSession.Metadata(id) with {
        Mesh = "cube", // a design template item: only these keep a design in their row
        Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false),
        Install = new ItemMetadataInstall(true, 0, 0, false, MapAttribute.none),
    };

    private GameSession StartInHome(params int[] layoutCubes) => StartPriced(1000, layoutCubes);

    private GameSession StartPriced(int mesoPrice, params int[] layoutCubes) {
        test = new TestGameSession();
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        test.SetTable(new FurnishingShopTable(new Dictionary<int, FurnishingShopTable.Entry> {
            [MesoCube] = new(MesoCube, true, FurnishingCurrencyType.Meso, mesoPrice),
            [MeretCube] = new(MeretCube, true, FurnishingCurrencyType.Meret, 30),
            [FlatCube] = new(FlatCube, true, FurnishingCurrencyType.Meso, mesoPrice),
            [PortalCube] = new(PortalCube, true, FurnishingCurrencyType.Meso, mesoPrice),
            [NotSoldCube] = new(NotSoldCube, false, FurnishingCurrencyType.Meso, 500),
        }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.Register(Furnishing(MesoCube), Furnishing(MeretCube), Furnishing(NotSoldCube),
            Furnishing(FlatCube) with { Install = new ItemMetadataInstall(false, 0, 0, false, MapAttribute.none) },
            Furnishing(PortalCube) with { Install = new ItemMetadataInstall(true, 0, 0, true, MapAttribute.none) });
        GameSession session = test.Start();
        session.Housing.InitNewHome("home", null);
        test.EnterHome();
        List<PlotCube> cubes = layoutCubes.Select((id, i) => {
            session.ItemMetadata.TryGet(id, out ItemMetadata? metadata);
            return new PlotCube(metadata!) { Type = PlotCube.CubeType.Default, Position = new Vector3B(-i, 0, 0) };
        }).ToList();
        session.Player.Value.Home.Layouts.Add(new HomeLayout(1, "layout", 10, 4, DateTimeOffset.UnixEpoch, cubes));
        return session;
    }

    private (int Count, int Cubes, Dictionary<byte, long> Costs) RequestBill(GameSession session) {
        test.TakeSent();
        new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(35);
            writer.WriteInt(1);
        }));
        byte[][] sent = test.TakeSent().ToArray();
        Assert.That(sent, Has.Length.EqualTo(1));
        var reader = new ByteReader(sent[0], 0);
        Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.ResponseCube));
        Assert.That(reader.ReadByte(), Is.EqualTo(0x24));
        int count = reader.ReadByte();
        int cubes = reader.ReadInt();
        var costs = new Dictionary<byte, long>();
        for (int i = 0; i < count; i++) {
            costs[reader.ReadByte()] = reader.ReadLong();
        }
        Assert.That(reader.Available, Is.EqualTo(0));
        return (count, cubes, costs);
    }

    // The bill is a long per money type; the price times the count was int math, so two cubes of 2^30 meso wrapped
    // to a negative total and the meso entry was dropped from the bill.
    [Test]
    public void ALargeTotal_DoesNotWrap() {
        const int price = 1 << 30;
        GameSession session = StartPriced(price, MesoCube, MesoCube);

        (int count, int cubes, Dictionary<byte, long> costs) = RequestBill(session);
        Assert.Multiple(() => {
            Assert.That(count, Is.EqualTo(1));
            Assert.That(cubes, Is.EqualTo(2));
            Assert.That(costs[(byte) FurnishingCurrencyType.Meso], Is.EqualTo(2L * price));
        });
    }

    [Test]
    public void AllCubesInStorage_SendsNoEntries() {
        GameSession session = StartInHome(MesoCube, MeretCube);
        Assert.That(session.Item.Furnishing.AddCube(MesoCube), Is.Not.Zero);
        Assert.That(session.Item.Furnishing.AddCube(MeretCube), Is.Not.Zero);

        (int count, int cubes, _) = RequestBill(session);
        Assert.Multiple(() => {
            Assert.That(count, Is.Zero);
            Assert.That(cubes, Is.Zero);
        });
    }

    [Test]
    public void OnlyMesoToPay_SendsTheMesoEntryOnly() {
        GameSession session = StartInHome(MesoCube, MesoCube, MeretCube);
        Assert.That(session.Item.Furnishing.AddCube(MeretCube), Is.Not.Zero);

        (int count, int cubes, Dictionary<byte, long> costs) = RequestBill(session);
        Assert.Multiple(() => {
            Assert.That(count, Is.EqualTo(1));
            Assert.That(cubes, Is.EqualTo(2));
            Assert.That(costs, Is.EqualTo(new Dictionary<byte, long> { [(byte) FurnishingCurrencyType.Meso] = 2000 }));
        });
    }

    // A layout bill (35) or blueprint load (65) of a slot the server has no row in is answered with 0x02 s_ugcmap_db,
    // as a layout load (48) is; both got no answer before.
    [TestCase(35)]
    [TestCase(65)]
    public void MissingSlot_IsAnsweredWithTheDbError(int command) {
        GameSession session = StartInHome(MesoCube);
        test.TakeSent();
        new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte((byte) command);
            writer.WriteInt(7);
        }));
        byte[] error = CubePacket.Error(UgcMapError.s_ugcmap_db).ToArray();
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(error) }));
    }

    // A layout (46) or blueprint (64) save the database refuses is answered with the save's own command and the
    // error byte, 0x2e or 0x40 s_ugcmap_db, as the client reads it; it was 0x02 (the plot purchase answer).
    [TestCase(46, false)]
    [TestCase(64, true)]
    public void FailedSave_IsAnsweredWithTheSaveCommand(int command, bool blueprint) {
        GameSession session = StartInHome();
        test.TakeSent();
        test.FailSave = context => context.ChangeTracker.Entries()
            .Any(entry => entry.State == EntityState.Added && entry.Entity is Maple2.Database.Model.HomeLayout);
        new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte((byte) command);
            writer.WriteInt(2);
            writer.WriteUnicodeString("layout");
        }));
        test.FailSave = null;
        byte[] error = CubePacket.SaveLayoutError(UgcMapError.s_ugcmap_db, blueprint).ToArray();
        Assert.Multiple(() => {
            Assert.That(error[2], Is.EqualTo(command));
            Assert.That(error[3], Is.EqualTo(13));
            Assert.That(error, Has.Length.EqualTo(4));
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(error) }));
        });
    }

    // The blueprint bill (ResponseCube 0x43 from a blueprint item) comes from the same RequestLayout.
    [Test]
    public void BlueprintBill_OfOwnedCubes_HasNoEntries() {
        GameSession session = StartInHome(MeretCube);
        Assert.That(session.Item.Furnishing.AddCube(MeretCube), Is.Not.Zero);

        Assert.That(session.Housing.RequestLayout(session.Player.Value.Home.Layouts[0], out (Dictionary<FurnishingCurrencyType, long> cubeCosts, int cubeCount) result), Is.True);
        Assert.Multiple(() => {
            Assert.That(result.cubeCosts, Is.Empty);
            Assert.That(result.cubeCount, Is.Zero);
        });
    }

    // The bill against what the apply takes. A plot of three cubes in a row on the first floor, 100,000 mesos and 1,000
    // merets in the wallet. The home is smaller than the layout, so an apply also shows in its area.
    private GameSession StartWallet(params (int ItemId, UgcItemLook? Look)[] wanted) {
        GameSession session = StartPriced(1000, wanted.Select(cube => cube.ItemId).ToArray());
        session.Field!.Players.Clear();
        HomeLayout layout = session.Player.Value.Home.Layouts[0];
        List<PlotCube> cubes = wanted.Select((cube, i) => {
            session.ItemMetadata.TryGet(cube.ItemId, out ItemMetadata? metadata);
            return new PlotCube(metadata!, template: cube.Look) { Type = PlotCube.CubeType.Default, Position = new Vector3B(-1 - i, -1, 1) };
        }).ToList();
        session.Player.Value.Home.Layouts[0] = new HomeLayout(1, layout.Name, 10, 4, DateTimeOffset.UnixEpoch, cubes);
        Assert.That(session.Player.Value.Home.SetArea(8), Is.True);
        session.Currency.Meso = 100_000;
        session.Currency.Meret = 1000;
        return session;
    }

    // Cubes the apply refuses for their cell, each beside one it buys: they were billed although nothing was taken.
    [TestCase(-1, -1, 1, MesoCube)] // the cell of the cube before it
    [TestCase(-10, 0, 1, MesoCube)] // past the layout's area of 10
    [TestCase(1, 0, 1, MesoCube)]
    [TestCase(-3, 0, 5, MesoCube)] // over its height of 4
    [TestCase(-3, 0, 0, FlatCube)] // not solid, on the floor
    [TestCase(-3, 0, 1, PortalCube)] // a home portal, inside
    public void ACubeThatCannotStandThere_IsNotOnTheBill(int x, int y, int z, int itemId) {
        GameSession session = StartWallet((MesoCube, null), (itemId, null));
        HomeLayout layout = session.Player.Value.Home.Layouts[0];
        session.ItemMetadata.TryGet(itemId, out ItemMetadata? metadata);
        session.Player.Value.Home.Layouts[0] = new HomeLayout(1, layout.Name, 10, 4, DateTimeOffset.UnixEpoch, [
            layout.Cubes[0], new PlotCube(metadata!) { Type = PlotCube.CubeType.Default, Position = new Vector3B(x, y, z) },
        ]);

        (_, int cubes, Dictionary<byte, long> costs) = RequestBill(session);
        (long meso, _, _) = Confirm(session);

        Assert.Multiple(() => {
            Assert.That(cubes, Is.EqualTo(1));
            Assert.That(costs, Is.EqualTo(new Dictionary<byte, long> { [(byte) FurnishingCurrencyType.Meso] = 1000 }));
            Assert.That(meso, Is.EqualTo(1000));
            Assert.That(Placed(session), Has.Length.EqualTo(1));
        });
    }

    // The money was spent elsewhere while the bill was open: one error, and nothing is placed, taken or changed. The
    // cubes the wallet could still pay were placed, and each other cube sent its own error. A wallet of just the cost pays.
    [TestCase(1999, 30, UgcMapError.s_err_ugcmap_not_enough_meso_balance)]
    [TestCase(2000, 29, UgcMapError.s_err_ugcmap_not_enough_merat_balance)]
    [TestCase(2000, 30, UgcMapError.s_ugcmap_ok)]
    public void AWalletTooShort_TakesNothing(long mesos, long merets, UgcMapError error) {
        GameSession session = StartWallet((MesoCube, null), (MesoCube, null), (MeretCube, null));
        byte area = session.Player.Value.Home.Area;
        RequestBill(session);
        session.Currency.Meso = mesos;
        session.Currency.Meret = merets;

        (long meso, long meret, string[] sent) = Confirm(session);

        bool pays = error == UgcMapError.s_ugcmap_ok;
        Assert.Multiple(() => {
            Assert.That((meso, meret), Is.EqualTo(pays ? (2000L, 30L) : (0L, 0L)));
            Assert.That(Placed(session), Has.Length.EqualTo(pays ? 3 : 0));
            Assert.That(session.Player.Value.Home.Area, Is.EqualTo(pays ? 10 : area));
            if (!pays) {
                Assert.That(sent, Is.EqualTo(new[] { Convert.ToHexString(CubePacket.Error(error).ToArray()) }));
            }
        });
    }

    private static UgcItemLook Look(string url) => new() { Id = 11, Url = url, Author = "maker", AccountId = 7, CharacterId = 8 };

    private static void Store(GameSession session, int itemId, UgcItemLook? look = null, long expiry = 0) {
        Item item = session.Field!.ItemDrop.CreateItem(itemId)!;
        item.ExpiryTime = expiry;
        Assert.That(session.Item.Furnishing.AddStorage(item, look, keepExpiry: true), Is.Not.Zero);
    }

    // The confirm of the bill (RequestCube 48); what it took of each money type.
    private (long Meso, long Meret, string[] Sent) Confirm(GameSession session, int command = 48) {
        (long meso, long meret) = (session.Currency.Meso, session.Currency.Meret);
        test.TakeSent();
        new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte((byte) command);
            writer.WriteInt(1);
        }));
        return (meso - session.Currency.Meso, meret - session.Currency.Meret, test.TakeSent().Select(Convert.ToHexString).ToArray());
    }

    private static PlotCube[] Placed(GameSession session) => session.Housing.GetOwnFieldPlot()!.Cubes.Values.ToArray();

    // Storage holds the player's own design of the item only; the layout wants plain pieces. The bill had no entries
    // (the client then applies with no question), and the apply bought each piece.
    [Test]
    public void PlainPieces_WithOnlyADesignInStorage_AreOnTheBill() {
        GameSession session = StartWallet((MesoCube, null), (MesoCube, null));
        Store(session, MesoCube, Look("ugc/a.png"));
        Store(session, MesoCube, Look("ugc/a.png"));

        (_, int cubes, Dictionary<byte, long> costs) = RequestBill(session);
        (long meso, long meret, _) = Confirm(session);

        Assert.Multiple(() => {
            Assert.That(cubes, Is.EqualTo(2));
            Assert.That(costs, Is.EqualTo(new Dictionary<byte, long> { [(byte) FurnishingCurrencyType.Meso] = 2000 }));
            Assert.That((meso, meret), Is.EqualTo((2000L, 0L)));
            Assert.That(Placed(session), Has.Length.EqualTo(2));
            Assert.That(session.Item.Furnishing.GetItem(MesoCube, "ugc/a.png")?.Amount, Is.EqualTo(2));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // Two pieces in two stacks (one of them expires): only the first stack was counted, so the bill asked for one.
    [Test]
    public void PiecesInTwoStacks_AreBothCounted() {
        GameSession session = StartWallet((MesoCube, null), (MesoCube, null), (MesoCube, null));
        Store(session, MesoCube);
        Store(session, MesoCube, expiry: DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds());

        (_, int cubes, Dictionary<byte, long> costs) = RequestBill(session);
        (long meso, _, _) = Confirm(session);

        Assert.Multiple(() => {
            Assert.That(cubes, Is.EqualTo(1));
            Assert.That(costs, Is.EqualTo(new Dictionary<byte, long> { [(byte) FurnishingCurrencyType.Meso] = 1000 }));
            Assert.That(meso, Is.EqualTo(1000));
            Assert.That(Placed(session), Has.Length.EqualTo(3));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A design is never bought, so a piece of one that is not in storage is not placed and not on the bill.
    [Test]
    public void ADesignNotInStorage_IsNotOnTheBill() {
        GameSession session = StartWallet((MesoCube, Look("ugc/a.png")), (MesoCube, Look("ugc/a.png")), (MesoCube, null));
        Store(session, MesoCube, Look("ugc/a.png"));

        (_, int cubes, Dictionary<byte, long> costs) = RequestBill(session);
        (long meso, _, _) = Confirm(session);

        Assert.Multiple(() => {
            Assert.That(cubes, Is.EqualTo(1));
            Assert.That(costs, Is.EqualTo(new Dictionary<byte, long> { [(byte) FurnishingCurrencyType.Meso] = 1000 }));
            Assert.That(meso, Is.EqualTo(1000));
            Assert.That(Placed(session).Select(cube => cube.Template?.Url).Order(), Is.EqualTo(new[] { null, "ugc/a.png" }));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A shop row with a price that is not sold: the apply refuses the piece, so the bill leaves it out.
    [Test]
    public void ARowThatIsNotSold_IsNotOnTheBill() {
        GameSession session = StartWallet((NotSoldCube, null), (MeretCube, null));

        (_, int cubes, Dictionary<byte, long> costs) = RequestBill(session);
        (long meso, long meret, _) = Confirm(session);

        Assert.Multiple(() => {
            Assert.That(cubes, Is.EqualTo(1));
            Assert.That(costs, Is.EqualTo(new Dictionary<byte, long> { [(byte) FurnishingCurrencyType.Meret] = 30 }));
            Assert.That((meso, meret), Is.EqualTo((0L, 30L)));
            Assert.That(Placed(session).Select(cube => cube.ItemId), Is.EqualTo(new[] { MeretCube }));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The storage changed while the bill was open: a piece it counted on is gone. The apply would take more than the
    // bill, so it is refused, nothing changes, and the new bill is sent; that one can be confirmed.
    [Test]
    public void StorageChangedAfterTheBill_IsRefusedWithTheNewBill() {
        GameSession session = StartWallet((MesoCube, null), (MesoCube, null));
        Store(session, MesoCube);
        byte area = session.Player.Value.Home.Area;
        (_, _, Dictionary<byte, long> costs) = RequestBill(session);
        Assert.That(costs[(byte) FurnishingCurrencyType.Meso], Is.EqualTo(1000));
        session.Item.Furnishing.GetItem(MesoCube)!.Amount = 0;

        (long meso, long meret, string[] sent) = Confirm(session);

        Assert.Multiple(() => {
            Assert.That((meso, meret), Is.EqualTo((0L, 0L)));
            Assert.That(Placed(session), Is.Empty);
            Assert.That(session.Player.Value.Home.Area, Is.EqualTo(area));
            Assert.That(sent, Is.EqualTo(new[] {
                Convert.ToHexString(CubePacket.Error(UgcMapError.s_ugcmap_not_for_sale).ToArray()),
                Convert.ToHexString(CubePacket.BuyCubes(new Dictionary<FurnishingCurrencyType, long> { [FurnishingCurrencyType.Meso] = 2000 }, 2).ToArray()),
            }));
        });

        (meso, _, _) = Confirm(session);
        Assert.That(meso, Is.EqualTo(2000));
        Assert.That(Placed(session), Has.Length.EqualTo(2));
    }

    // More in storage than when the bill was made: the apply takes less than the bill, which is fine.
    [Test]
    public void MoreInStorageAfterTheBill_TakesLess() {
        GameSession session = StartWallet((MesoCube, null), (MesoCube, null));
        RequestBill(session);
        Store(session, MesoCube);

        Assert.That(Confirm(session).Meso, Is.EqualTo(1000));
        Assert.That(Placed(session), Has.Length.EqualTo(2));
    }

    // An apply that costs something with no bill shown for it takes nothing: 48 for a layout, 65 for a blueprint slot,
    // which the client loads in the planner only.
    [TestCase(48)]
    [TestCase(65)]
    public void WithNoBillShown_NothingIsTaken(int command) {
        GameSession session = StartWallet((MesoCube, null));
        Home home = session.Player.Value.Home;
        home.Blueprints.Add(home.Layouts[0]);

        (long meso, _, string[] sent) = Confirm(session, command);

        Assert.Multiple(() => {
            Assert.That(meso, Is.Zero);
            Assert.That(Placed(session), Is.Empty);
            Assert.That(sent[0], Is.EqualTo(Convert.ToHexString(CubePacket.Error(UgcMapError.s_ugcmap_not_for_sale).ToArray())));
        });
    }

    // A blueprint item's bill (its use) and its confirm (RequestCube 70): the same rule, and the blueprint stays staged
    // for the new bill.
    [Test]
    public void ABlueprintsBill_HoldsForItsApply() {
        const long itemUid = 7001;
        GameSession session = StartWallet((MesoCube, null), (MesoCube, null));
        Store(session, MesoCube);
        HomeLayout stored;
        using (GameStorage.Request db = test.Storage.Context()) {
            stored = db.SaveHomeLayout(session.Player.Value.Home.Layouts[0])!;
        }
        session.Housing.StagedItemBlueprint = new ItemBlueprint { BlueprintUid = stored.Uid };
        session.Housing.StagedBlueprintItemUid = itemUid;
        Assert.That(session.Housing.ShowBill(stored, out (Dictionary<FurnishingCurrencyType, long> cubeCosts, int cubeCount) bill), Is.True);
        Assert.That(bill.cubeCosts[FurnishingCurrencyType.Meso], Is.EqualTo(1000));
        session.Item.Furnishing.GetItem(MesoCube)!.Amount = 0;

        string[] Apply() {
            test.TakeSent();
            new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(70);
                writer.WriteLong(itemUid);
            }));
            return test.TakeSent().Select(Convert.ToHexString).ToArray();
        }

        string[] refused = Apply();
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso, Is.EqualTo(100_000));
            Assert.That(session.Housing.StagedBlueprintItemUid, Is.EqualTo(itemUid));
            Assert.That(refused, Is.EqualTo(new[] {
                Convert.ToHexString(CubePacket.Error(UgcMapError.s_ugcmap_not_for_sale).ToArray()),
                Convert.ToHexString(CubePacket.CalculateEstimate(new Dictionary<FurnishingCurrencyType, long> { [FurnishingCurrencyType.Meso] = 2000 }, 2, preview: false).ToArray()),
            }));
        });

        Apply();
        Assert.That(session.Currency.Meso, Is.EqualTo(98_000));
        Assert.That(Placed(session), Has.Length.EqualTo(2));
    }
}
