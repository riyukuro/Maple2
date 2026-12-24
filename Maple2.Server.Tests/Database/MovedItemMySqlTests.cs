using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Database;

// An item that leaves the bag for a pet's bag or the ground, and one that comes back from the pet's: wherever its store
// stops, the rows and memory hold all of it once.
public class MovedItemMySqlTests : MySqlSessionTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const int PetId = 60000001, Potion = 20000005;

    private Item pet = null!, stack = null!;
    private PetManager manager = null!;
    private ItemCollection petBag = null!;

    private Item? Setup(int inPet) {
        Login();
        ItemMetadata petData = TestGameSession.Metadata(PetId, type: 11, slotMax: 1);
        pet = test.Store(petData with { Property = petData.Property with { PetId = PetId } });
        stack = test.Store(Stack(Potion), 5);
        Item? held = null;
        if (inPet > 0) {
            using GameStorage.Request db = test.Storage.Context();
            held = db.CreateItem(pet.Uid, new Item(Stack(Potion), 1, inPet) { Slot = 0 });
        }
        Start();
        test.EnterMap(TestGameSession.Map(2000001));
        var fieldPet = (FieldPet) RuntimeHelpers.GetUninitializedObject(typeof(FieldPet));
        typeof(FieldPet).GetField(nameof(FieldPet.Pet), Any)!.SetValue(fieldPet, session.Item.Inventory.Get(pet.Uid)!);
        manager = (PetManager) RuntimeHelpers.GetUninitializedObject(typeof(PetManager));
        petBag = new ItemCollection(6);
        if (held != null) {
            petBag.Add(held);
        }
        typeof(PetManager).GetField("session", Any)!.SetValue(manager, session);
        typeof(PetManager).GetField("pet", Any)!.SetValue(manager, fieldPet);
        typeof(PetManager).GetField("items", Any)!.SetValue(manager, petBag);
        typeof(PetManager).GetField("config", Any)!.SetValue(manager, new PetConfig());
        session.Pet = manager;
        test.TakeSent();
        return held;
    }

    private int InPet => petBag.Where(item => item.Id == Potion).Sum(item => item.Amount);

    // Every write to an item row fails, from the write numbered first on.
    private void FailItemWrites(int first) {
        int write = 0;
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>()
            .Any(entry => entry.State != Microsoft.EntityFrameworkCore.EntityState.Unchanged) && ++write >= first;
    }

    private void AssertAllOfIt(int total, string at) {
        Assert.That(BagCount(Potion) + InPet, Is.EqualTo(total), $"{at}: in memory");
        Assert.That(StoredCount(Potion) + StoredCount(Potion, pet.Uid), Is.EqualTo(total), $"{at}: in the database");
    }

    [Test]
    public void ADepositThatIsNotStored_StaysInTheBag([Values(5, 2)] int amount, [Values(1, 2)] int write) {
        Setup(inPet: 0);
        FailItemWrites(write);
        manager.Add(stack.Uid, 0, amount);
        AssertAllOfIt(5, "stopped");
        test.FailSave = null;
        SaveAll();
        AssertAllOfIt(5, "after the next save");
        Assert.That((BagCount(Potion), InPet), Is.EqualTo((StoredCount(Potion), StoredCount(Potion, pet.Uid))));
    }

    [Test]
    public void AWithdrawThatIsNotStored_StaysInThePetsBag([Values(4, 2)] int amount, [Values(1, 2)] int write) {
        Item held = Setup(inPet: 4)!;
        FailItemWrites(write);
        manager.Remove(held.Uid, -1, amount);
        AssertAllOfIt(9, "stopped");
        test.FailSave = null;
        SaveAll();
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SaveItems(pet.Uid, petBag.ToArray()), Is.True);
        }
        AssertAllOfIt(9, "after the next save");
    }

    private void Drop(int amount) => new ItemInventoryHandler().Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(4);
        writer.WriteLong(stack.Uid);
        writer.WriteInt(amount);
    }));

    [Test]
    public void ADropThatIsNotStored_StaysInTheBag([Values(5, 2)] int amount, [Values(1, 2)] int write) {
        Setup(inPet: 0);
        FailItemWrites(write);
        Drop(amount);
        if (write == 2) { // a drop has one write, so it is done: none is left that could be refused after the first
            test.FailSave = null;
            Assert.That((BagCount(Potion), StoredCount(Potion)), Is.EqualTo((5 - amount, 5 - amount)));
            return;
        }
        test.FailSave = null;
        Assert.That(((System.Collections.ICollection) typeof(FieldManager).GetField("fieldItems", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session.Field)!).Count, Is.Zero);
        AssertAllOfIt(5, "stopped");
        SaveAll();
        AssertAllOfIt(5, "after the next save");
    }

    // A dropped item is no longer the character's before anybody can take it.
    [Test]
    public void ADroppedItemHasLeftTheCharacter([Values(5, 2)] int amount) {
        Setup(inPet: 0);
        Drop(amount);
        Assert.That(BagCount(Potion), Is.EqualTo(5 - amount));
        Assert.That((StoredCount(Potion), Row(stack.Uid).Owner == 0), Is.EqualTo((5 - amount, amount == 5)));
    }
}
