using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;

namespace Maple2.Server.Tests.Game;

// A summoned pet picks a drop its loot flags take (FieldPet.NextFollowTask, PetPickRules): the owner's client asks for
// the pickup only while the pet's NpcControl entry has the battle bit (flags 2) or the pick state (0x32). The pet walks
// to a drop out of its reach in the pick state, stands on one in its reach with the flags at 2, and goes back to 0 once
// the drop is gone. A drop for another player, or one its flags leave, is not picked. The ids are made up.
public class PetPickTests : NpcCastFixture {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const byte PickState = 0x32;
    private FieldPet pet = null!;

    [TearDown]
    public void DisposePet() => pet?.Dispose();

    private void Summon(PetLootConfig? loot = null) {
        StartCaster(["Idle_A"]);
        Assert.That(Field.NpcMetadata.TryGet(CasterId, out NpcMetadata? metadata), Is.True);
        var petMetadata = (PetMetadata) RuntimeHelpers.GetUninitializedObject(typeof(PetMetadata)) with {
            Id = CasterId, NpcId = CasterId, Type = 0, Distance = new PetMetadataDistance(3000, 300, 5000), Effect = [],
        };
        Vector3 at = new(200, 0, 0);
        pet = new FieldPet(Field, 950, Field.Navigation.AddAgent(metadata!, at), new Npc(metadata!, null),
            new Item(TestGameSession.Metadata(61100010, type: 11, slotMax: 1)), petMetadata, string.Empty, test.Session.Player) {
            Position = at, Origin = at,
        };
        Field.Pets[pet.ObjectId] = pet;
        // Past its spawn state (no Regen_A): the pet stands idle.
        pet.MovementState.Update(System.Environment.TickCount64);
        test.Session.Player.Position = Vector3.Zero;
        var manager = (PetManager) RuntimeHelpers.GetUninitializedObject(typeof(PetManager));
        typeof(PetManager).GetField("session", Any)!.SetValue(manager, test.Session);
        typeof(PetManager).GetField("pet", Any)!.SetValue(manager, pet);
        typeof(PetManager).GetField("config", Any)!.SetValue(manager, new PetConfig(lootConfig: loot));
        test.Session.Pet = manager;
        test.TakeSent();
    }

    private FieldItem Drop(Vector3 at, long receiverId = 0) =>
        Field.SpawnItem(at, Vector3.Zero, new Item(TestGameSession.Metadata(20000001, type: 2), 1, 1), null, receiverId);

    // The flags byte and the state of the pet's NpcControl entry (a pet is no boss: no target id before the state).
    private (byte Flags, byte State) Entry() {
        byte[] packet = NpcControlPacket.Control(pet).ToArray();
        // op 2, count 2, length 2, object id 4, flags 1, position 6, rotation 2, velocity 6, speed 2, state 1
        return (packet[10], packet[27]);
    }

    [Test]
    public void ADropInReach_ThePetStandsOnItWithTheBattleBit() {
        Summon();
        Assert.That(Entry().Flags, Is.EqualTo(0), "a summoned pet starts with the flags at 0");
        FieldItem drop = Drop(new Vector3(300, 0, 0));
        pet.NextFollowTask();
        Assert.Multiple(() => {
            Assert.That(Entry().Flags, Is.EqualTo(2));
            Assert.That(Entry().State, Is.EqualTo(PickState));
        });

        Field.RemoveItem(drop.ObjectId);
        pet.NextFollowTask();
        Assert.Multiple(() => {
            Assert.That(Entry().Flags, Is.EqualTo(0), "the bit falls once the drop is gone");
            Assert.That(Entry().State, Is.Not.EqualTo(PickState));
        });
    }

    [Test]
    public void ADropOutOfReach_ThePetWalksToItInThePickState() {
        Summon();
        Drop(new Vector3(800, 0, 0));
        Assert.That(pet.NextFollowTask(), Is.Not.Null);
        Assert.Multiple(() => {
            Assert.That(Entry().State, Is.EqualTo(PickState));
            Assert.That(Entry().Flags, Is.EqualTo(0), "the bit rises only at the drop");
        });
    }

    [Test]
    public void ADropTooFar_IsLeft() {
        Summon();
        Drop(new Vector3(200 + 1100, 0, 0));
        pet.NextFollowTask();
        Assert.That(Entry().State, Is.Not.EqualTo(PickState));
    }

    [Test]
    public void AnotherPlayersDrop_IsLeft() {
        Summon();
        Drop(new Vector3(300, 0, 0), receiverId: test.Session.CharacterId + 1);
        pet.NextFollowTask();
        Assert.Multiple(() => {
            Assert.That(Entry().Flags, Is.EqualTo(0));
            Assert.That(Entry().State, Is.Not.EqualTo(PickState));
        });
    }

    [Test]
    public void ALootFlagOff_LeavesThatItem() {
        Summon(new PetLootConfig(true, true, true, true, true, Consumable: false, true, false, 1, true));
        Drop(new Vector3(300, 0, 0));
        pet.NextFollowTask();
        Assert.Multiple(() => {
            Assert.That(Entry().Flags, Is.EqualTo(0));
            Assert.That(Entry().State, Is.Not.EqualTo(PickState));
        });
    }

    [Test]
    public void AWildPet_DoesNotPick() {
        StartCaster(["Idle_A"]);
        Assert.That(Field.NpcMetadata.TryGet(CasterId, out NpcMetadata? metadata), Is.True);
        var petMetadata = (PetMetadata) RuntimeHelpers.GetUninitializedObject(typeof(PetMetadata)) with {
            Id = CasterId, NpcId = CasterId, Type = 0, Distance = new PetMetadataDistance(3000, 300, 5000), Effect = [],
        };
        Vector3 at = new(200, 0, 0);
        pet = new FieldPet(Field, 950, Field.Navigation.AddAgent(metadata!, at), new Npc(metadata!, null),
            new Item(TestGameSession.Metadata(61100010, type: 11, slotMax: 1)), petMetadata, string.Empty) {
            Position = at, Origin = at,
        };
        pet.MovementState.Update(System.Environment.TickCount64);
        Drop(new Vector3(300, 0, 0));
        pet.NextFollowTask();
        Assert.Multiple(() => {
            Assert.That(Entry().Flags, Is.EqualTo(0));
            Assert.That(Entry().State, Is.Not.EqualTo(PickState));
        });
    }
}
