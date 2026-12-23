using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// An object whose row has an <item code rank consume> (KR and NA: 80 rows take an item, 77 need one held; e.g. the
// Iron Door 10000509 of room 21017001 takes key 30000332): the client uses it only while it holds the item at the
// row's rank (the item's own rank when 0) and at least consume of it (CInteractObject::CheckItemRequirement), and
// shows notice 0x7c9 with the item's name on result 4. The rows here are made up after those.
public class InteractItemTests {
    private const int Key = 30000332;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private FieldInteract interact = null!;

    private static InteractObjectMetadata Row(int itemId, int consume, int rank = 0, InteractType type = InteractType.Mesh) {
        return new InteractObjectMetadata(10000509, type, Collection: 0, ReactCount: 1, TargetPortalId: 0, GuildPosterId: 0, WeaponItemId: 0,
            new InteractObjectMetadataItem(itemId, consume, rank, 0, 0), new InteractObjectMetadataTime(3000000, 2000, 0),
            new InteractObjectMetadataDrop(0, [], [], 0, 0), new InteractObjectMetadataEffect([], [], 0, 0), []);
    }

    // A session holding the given stacks of the key (each at rarity 1, the key's own rank), next to the object "ab".
    private void Start(InteractObjectMetadata row, params int[] stacks) {
        test = new TestGameSession();
        ItemMetadata key = TestGameSession.Metadata(Key, slotMax: 100);
        test.Register(key);
        foreach (int amount in stacks) {
            test.Store(key, amount);
        }
        test.SetServerTable(new BonusGameTable(new Dictionary<int, BonusGameTable.Game>(), new Dictionary<int, BonusGameTable.Drop>()));
        test.Start();
        IInteractObject mesh = row.Type == InteractType.Ui
            ? new InteractUiObject("ab", new Ms2SimpleUiObject(row.Id, Vector3.Zero, Vector3.Zero))
            : new InteractMeshObject("ab", new Ms2InteractMesh(row.Id, Vector3.Zero, Vector3.Zero));
        interact = test.AddInteract(row, mesh);
        session.Player.Position = Vector3.Zero;
        test.TakeSent();
    }

    // The result codes (13) the end of "ab" sends.
    private List<byte> End() {
        session.InteractStartTick = session.Field!.FieldTick - 2000; // the row's cast is over
        new InteractObjectHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteInt(1);
            writer.WriteString("ab");
        }));
        var results = new List<byte>();
        foreach (byte[] packet in test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.InteractObject)) {
            var reader = new ByteReader(packet, 2);
            if (reader.ReadByte() == 13) {
                results.Add(reader.ReadByte());
            }
        }
        return results;
    }

    private int Held() => session.Item.Inventory.Find(Key).Sum(item => item.Amount);

    [Test]
    public void NoKey_IsRefusedWithTheItemNotice_AndTheDoorStays() {
        Start(Row(Key, 1));
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.s_interact_result_item }));
            Assert.That((byte) InteractResult.s_interact_result_item, Is.EqualTo(4));
            Assert.That(interact.State, Is.EqualTo(InteractState.Reactable));
        });
    }

    [Test]
    public void WithTheKey_ExactlyOneIsTaken() {
        Start(Row(Key, 1), 3);
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.none }));
            Assert.That(Held(), Is.EqualTo(2));
            Assert.That(interact.State, Is.EqualTo(InteractState.Normal));
        });
        // The used door takes nothing more and answers nothing.
        Assert.Multiple(() => {
            Assert.That(End(), Is.Empty);
            Assert.That(Held(), Is.EqualTo(2));
        });
    }

    [Test]
    public void TheLastKey_IsTaken() {
        Start(Row(Key, 1), 1);
        End();
        Assert.Multiple(() => {
            Assert.That(Held(), Is.EqualTo(0));
            Assert.That(interact.State, Is.EqualTo(InteractState.Normal));
        });
    }

    // consume 50 (KR and NA have one such row): fewer is refused and keeps them all, 50 over two stacks takes 50.
    [Test]
    public void Consume50_NeedsFifty_AndTakesFifty() {
        Start(Row(Key, 50), 30, 19);
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.s_interact_result_item }));
            Assert.That(Held(), Is.EqualTo(49));
            Assert.That(interact.State, Is.EqualTo(InteractState.Reactable));
        });

        Start(Row(Key, 50), 30, 30);
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.none }));
            Assert.That(Held(), Is.EqualTo(10));
        });
    }

    // consume 0 (77 rows): one must be held, none is taken.
    [Test]
    public void Consume0_NeedsOneHeld_AndTakesNone() {
        Start(Row(Key, 0));
        Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.s_interact_result_item }));

        Start(Row(Key, 0), 1);
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.none }));
            Assert.That(Held(), Is.EqualTo(1));
        });
    }

    // A UI object (type 3, rank 1, consume 0 in the data) keeps its state but still needs the item.
    [Test]
    public void AUiObject_NeedsTheItemToo() {
        Start(Row(Key, 0, rank: 1, type: InteractType.Ui));
        Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.s_interact_result_item }));

        Start(Row(Key, 0, rank: 1, type: InteractType.Ui), 1);
        Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.none }));
    }

    // A row naming a rank (13 rows name rank 5) needs the item at that rank: the key held at its own rank 1 is refused.
    [Test]
    public void ARowRank_NeedsThatRank() {
        Start(Row(Key, 1, rank: 5), 3);
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.s_interact_result_item }));
            Assert.That(Held(), Is.EqualTo(3));
        });
    }

    // A used door answers nothing, not even to a player without the key: the client tests the object's state before
    // its gates (CInteractObject::vfunc_4) and shows no refusal for a used object.
    [Test]
    public void AUsedDoor_AnswersNoRefusal() {
        Start(Row(Key, 1), 1);
        Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.none }));
        Assert.Multiple(() => {
            Assert.That(Held(), Is.EqualTo(0));
            Assert.That(End(), Is.Empty);
            Assert.That(interact.State, Is.EqualTo(InteractState.Normal));
        });
    }

    // A locked or expired stack is neither counted nor taken: the key comes from the spendable stack, and a bag holding
    // only locked or expired keys is refused and keeps them.
    [Test]
    public void LockedAndExpiredStacks_AreNotTaken() {
        Start(Row(Key, 1), 5, 1);
        session.Item.Inventory.Find(Key).First(item => item.Amount == 5).IsLocked = true;
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.none }));
            Assert.That(session.Item.Inventory.Find(Key).Select(item => item.Amount), Is.EqualTo(new[] { 5 }));
        });

        Start(Row(Key, 1), 5);
        session.Item.Inventory.Find(Key).Single().IsLocked = true;
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.s_interact_result_item }));
            Assert.That(Held(), Is.EqualTo(5));
            Assert.That(interact.State, Is.EqualTo(InteractState.Reactable));
        });

        // Find (Held) skips an expired stack: its own amount is read.
        Start(Row(Key, 1), 5);
        Item expired = session.Item.Inventory.Find(Key).Single();
        expired.ExpiryTime = 1;
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.s_interact_result_item }));
            Assert.That(expired.Amount, Is.EqualTo(5));
            Assert.That(interact.State, Is.EqualTo(InteractState.Reactable));
        });
    }

    // A row with no item is used as before.
    [Test]
    public void NoItemRow_IsUsed() {
        Start(Row(0, 0));
        Assert.Multiple(() => {
            Assert.That(End(), Is.EqualTo(new[] { (byte) InteractResult.none }));
            Assert.That(interact.State, Is.EqualTo(InteractState.Normal));
        });
    }
}
