using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;
using Item = Maple2.Model.Game.Item;

namespace Maple2.Server.Tests.Database;

// Item boxes on MySQL: the box, the item and the mesos it gives are one transaction, whichever of its writes fails, and
// the open is answered. Runs only when MS2_TEST_GAME_DB holds the connection string of a scratch MySQL game database.
public class ItemBoxMySqlTests {
    private const int BoxId = 20300921;
    private const int Prize = 20000921;
    private const int Mesos = 90000001;
    private const int DropBoxId = 100;
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Item box = null!;
    private IDisposable? held;
    private StoreFaults faults = null!;

    private void Login(int boxes) {
        if (Connection == null) {
            Assert.Ignore("a box's rollback needs a real database: set MS2_TEST_GAME_DB");
        }
        faults = new StoreFaults();
        test = new TestGameSession(new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection))
            .AddInterceptors(faults.Interceptors).Options);
        held = GameStorage.HoldOwners(test.AccountId, test.CharacterId);
        test.Register(TestGameSession.Metadata(Prize, slotMax: 1000), TestGameSession.Metadata(Mesos));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>> {
            [DropBoxId] = TestGameSession.DropBox([(Mesos, 7)], [(Prize, 1)]),
        }));
        test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
        box = test.Store(TestGameSession.Metadata(BoxId, slotMax: 1000,
            function: new ItemMetadataFunction(ItemFunction.OpenItemBox, "OpenItemBox", $"0,0,0,{DropBoxId}", false)), amount: boxes);
        test.Start();
        session.Currency.Meso = 500;
        Assume.That(session.SavePurchase(), Is.True, "the wallet stored before the open");
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() {
        DatabaseRequest<Ms2Context>.CommitFault = null;
        if (test != null) {
            test.FailSave = null;
        }
        held?.Dispose();
        held = null;
    }

    private (int Boxes, int Prizes, long Meso) Stored() {
        using var context = new Ms2Context(test.Options);
        int Amount(int itemId) => context.Item.AsNoTracking().Where(row => row.ItemId == itemId && row.OwnerId == test.CharacterId).Sum(row => row.Amount);
        return (Amount(BoxId), Amount(Prize), test.StoredMeso());
    }

    private (int Boxes, int Prizes, long Meso) InMemory() {
        int Amount(int itemId) => session.Item.Inventory.Find(itemId).Sum(item => item.Amount);
        return (Amount(BoxId), Amount(Prize), session.Currency.Meso);
    }

    // Fifty boxes are one store: two commits, the store and the bag's one save after it. Before, each
    // box was a store of its own and each item one more: a hundred commits, on the field's thread.
    [Test]
    public void FiftyBoxes_AreOneStore() {
        Login(boxes: 60);
        Assert.That(session.ItemBox.Open(box), Is.EqualTo(ItemBoxError.ok));
        faults.Committed = 0;

        Assert.That(session.ItemBox.Open(box, 50), Is.EqualTo(ItemBoxError.ok));

        Assert.That(session.ItemBox.BoxCount, Is.EqualTo(50));
        Assert.That(faults.Committed, Is.InRange(1, 2));
        Assert.That((Stored(), InMemory()), Is.EqualTo(((9, 51, 857L), (9, 51, 857L))));
        using (GameStorage.Request db = test.Storage.Context()) {
            session.Item.Inventory.Save(db); // the bag's part of the next session save
        }
        Assert.That((Stored(), InMemory()), Is.EqualTo(((9, 51, 857L), (9, 51, 857L))));
    }

    // item: the given item's row; box: the boxes taken, written after the items and the wallet; wallet: the character's row with the mesos; mark: the store's last write; commit: the
    // connection lost before it.
    [TestCase("item", 2)]
    [TestCase("item", 50)]
    [TestCase("wallet", 50)]
    [TestCase("box", 50)]
    [TestCase("mark", 50)]
    [TestCase("commit", 50)]
    public void AFailedWrite_KeepsTheBoxAndTheWallet(string failure, int open) {
        Login(boxes: open + 1);
        switch (failure) {
            case "item":
                test.FailSave = TestGameSession.NewItem(Prize);
                break;
            case "box":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>()
                    .Any(entry => entry.State == EntityState.Modified && entry.Entity.ItemId == BoxId);
                break;
            case "wallet":
                test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Character>().Any(entry => entry.State == EntityState.Modified);
                break;
            case "mark":
                faults.Statement = "store-mark";
                break;
            case "commit":
                DatabaseRequest<Ms2Context>.CommitFault = after => {
                    if (!after) {
                        DatabaseRequest<Ms2Context>.CommitFault = null;
                        throw new InvalidOperationException("the commit failed");
                    }
                };
                break;
        }

        ItemBoxError refused = session.ItemBox.Open(box, open);
        test.FailSave = null;
        faults.Statement = null;

        Assert.Multiple(() => {
            Assert.That(refused, Is.Not.EqualTo(ItemBoxError.ok));
            Assert.That(session.ItemBox.BoxCount, Is.Zero);
            Assert.That(Stored(), Is.EqualTo((open + 1, 0, 500L)));
            Assert.That(InMemory(), Is.EqualTo((open + 1, 0, 500L)));
        });
        Assert.That(session.ItemBox.Open(box, open), Is.EqualTo(ItemBoxError.ok));
        Assert.That((Stored(), InMemory()), Is.EqualTo(((1, open, 500L + 7 * open), (1, open, 500L + 7 * open))));
    }

    // The commit's answer is lost but the box is stored: it is given, once.
    [TestCase(1)]
    [TestCase(50)]
    public void ACommitWhoseAnswerIsLost_IsGivenOnce(int open) {
        Login(boxes: open + 1);
        faults.LoseCommitAnswer = true;

        Assert.That(session.ItemBox.Open(box, open), Is.EqualTo(ItemBoxError.ok));

        Assert.That((Stored(), InMemory()), Is.EqualTo(((1, open, 500L + 7 * open), (1, open, 500L + 7 * open))));
    }
}
