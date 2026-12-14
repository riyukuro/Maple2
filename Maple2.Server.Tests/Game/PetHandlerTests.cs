using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.PacketLib.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// The pet modes against the client's own checks. A pet switch (mode 3) comes from the client after its own state and field checks only (mypc.cpp FUN_14152b8d0);
// a next pet that is not in the pet bag, or that the field or the character's level refuses, leaves the summoned
// pet out. Before, the summoned pet was put away first and nothing came back.
public class PetHandlerTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const int PetId = 60000001;

    private static (TestGameSession Test, GameSession Session, PetManager Summoned, Item Other) Setup(bool fieldPet = true, int otherLevel = 0) {
        var test = new TestGameSession();
        ItemMetadata petData = TestGameSession.Metadata(PetId, type: 11, slotMax: 1);
        petData = petData with { Property = petData.Property with { PetId = PetId } };
        Item pet = test.Store(petData);
        Item other = test.Store(petData with { Id = PetId + 1, Limit = petData.Limit with { Level = otherLevel } });
        GameSession session = test.Start();
        MapMetadata map = TestGameSession.Map(2000001) with {
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, fieldPet),
        };
        test.EnterMap(map);
        session.Player.Value.Character.Level = 10;

        var fieldPetObject = (FieldPet) RuntimeHelpers.GetUninitializedObject(typeof(FieldPet));
        typeof(FieldPet).GetField(nameof(FieldPet.Pet), Any)!.SetValue(fieldPetObject, session.Item.Inventory.Get(pet.Uid)!);
        var manager = (PetManager) RuntimeHelpers.GetUninitializedObject(typeof(PetManager));
        typeof(PetManager).GetField("session", Any)!.SetValue(manager, session);
        typeof(PetManager).GetField("pet", Any)!.SetValue(manager, fieldPetObject);
        typeof(PetManager).GetField("items", Any)!.SetValue(manager, new ItemCollection(0));
        typeof(PetManager).GetField("config", Any)!.SetValue(manager, new PetConfig());
        session.Pet = manager;
        test.TakeSent();
        return (test, session, manager, other);
    }

    private static void Switch(GameSession session, long uid) {
        var handler = new PetHandler { BanWordStorage = null! };
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(3);
            writer.WriteLong(uid);
        }));
    }

    [Test]
    public void ASwitchToAPetNotInTheBag_KeepsTheSummonedPet() {
        (TestGameSession test, GameSession session, PetManager summoned, _) = Setup();

        Switch(session, 999999);

        Assert.Multiple(() => {
            Assert.That(session.Pet, Is.SameAs(summoned));
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    [Test]
    public void ASwitchToAPetAboveTheCharactersLevel_KeepsTheSummonedPet() {
        (TestGameSession test, GameSession session, PetManager summoned, Item other) = Setup(otherLevel: 11);
        Assert.That(session.Item.Inventory.Get(other.Uid, InventoryType.Pets), Is.Not.Null);

        Switch(session, other.Uid);

        Assert.Multiple(() => {
            Assert.That(session.Pet, Is.SameAs(summoned));
            Assert.That(test.TakeSent(), Is.Empty);
            Assert.That(PetHandler.CanSwitchTo(session, other.Uid), Is.False);
        });
        session.Player.Value.Character.Level = 11;
        Assert.That(PetHandler.CanSwitchTo(session, other.Uid), Is.True);
    }

    [Test]
    public void ASwitchInAFieldWithoutPets_KeepsTheSummonedPet() {
        (TestGameSession test, GameSession session, PetManager summoned, Item other) = Setup(fieldPet: false);

        Switch(session, other.Uid);

        Assert.Multiple(() => {
            Assert.That(session.Pet, Is.SameAs(summoned));
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    // The auto-potion window writes one entry per row, two rows (Unk_PetOptions::Write); a longer list is refused
    // and the stored settings stay as they were.
    [Test]
    public void APotionListLongerThanTheWindow_IsRefused() {
        (TestGameSession test, GameSession session, _, _) = Setup();
        var handler = new PetHandler { BanWordStorage = null! };
        ByteReader Potions(int count) => TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteByte((byte) count);
            for (int i = 0; i < count; i++) {
                writer.WriteInt(i);
                writer.WriteFloat(0.5f);
                writer.WriteInt(20000001 + i);
            }
        });
        var config = (PetConfig) typeof(PetManager).GetField("config", Any)!.GetValue(session.Pet)!;

        handler.Handle(session, Potions(3));
        Assert.Multiple(() => {
            Assert.That(config.PotionConfig, Is.Empty);
            Assert.That(test.TakeSent(), Is.Empty);
        });

        handler.Handle(session, Potions(2));
        Assert.Multiple(() => {
            Assert.That(config.PotionConfig, Has.Length.EqualTo(2));
            Assert.That(test.TakeSent(), Has.Count.EqualTo(1));
        });
    }

    // Mode 6 stores the pet's loot window and answers with it; a session without a pet has nothing to store.
    [Test]
    public void ALootConfig_IsStoredAndAnswered() {
        (TestGameSession test, GameSession session, _, _) = Setup();
        var handler = new PetHandler { BanWordStorage = null! };
        var config = (PetConfig) typeof(PetManager).GetField("config", Any)!.GetValue(session.Pet)!;
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(6);
            foreach (bool flag in new[] { true, false, true, false, true, false, true, false }) {
                writer.WriteBool(flag);
            }
            writer.WriteInt(3);
            writer.WriteBool(true);
        }));
        Assert.Multiple(() => {
            Assert.That(config.LootConfig.Mesos, Is.True);
            Assert.That(config.LootConfig.Merets, Is.False);
            Assert.That(config.LootConfig.Rarity, Is.EqualTo(3));
            Assert.That(config.LootConfig.Enabled, Is.True);
            Assert.That(test.TakeSent(), Has.Count.EqualTo(1));
        });

        session.Pet = null;
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(6)));
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // Mode 1 names a pet uid: only the summoned pet is put away, another uid leaves it out.
    [Test]
    public void AnUnSummonOfAnotherUid_KeepsTheSummonedPet() {
        (TestGameSession test, GameSession session, PetManager summoned, _) = Setup();
        var handler = new PetHandler { BanWordStorage = null! };
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteLong(session.Pet!.Pet.Uid + 1);
        }));
        Assert.Multiple(() => {
            Assert.That(session.Pet, Is.SameAs(summoned));
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    // Mode 4 (rename): the client enforces constants.xml PetNameLengthMin and PetNameLengthMax
    // (CBanTextChecker::CheckPetName, commonstringtable.cpp:754-761; PetInfoBasic::OnChangeName,
    // tabcontentspetinfo.cpp:583-590). KR sets 2..12 and NA 2..25; names outside the table limits are refused.
    [Test]
    public void Rename_UsesConstantsTablePetNameLengthLimits() {
        (TestGameSession test, GameSession session, _, _) = Setup();
        session.Pet!.Pet.Pet = new ItemPet { Name = "Init", RenameRemaining = 5 };
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { PetNameLengthMin = 2, PetNameLengthMax = 12 });
        var handler = new PetHandler { BanWordStorage = TestGameSession.BanWords("bad") };

        void SendRename(string name) {
            handler.Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(4);
                writer.WriteUnicodeString(name);
            }));
        }

        // Below min (1 < 2) and above KR max (13 > 12) are refused; an over-limit banned name sends nothing.
        SendRename("a");
        SendRename("abcdefghijklm");
        SendRename("aaaaaaaaaaabad");
        Assert.Multiple(() => {
            Assert.That(session.Pet.Pet.Pet.Name, Is.EqualTo("Init"));
            Assert.That(test.TakeSent(), Is.Empty);
        });

        // A name within 2..12 is accepted.
        SendRename("abcdefghijkl");
        Assert.That(session.Pet.Pet.Pet.Name, Is.EqualTo("abcdefghijkl"));
        test.TakeSent();

        // With NA's PetNameLengthMax = 25, 25 characters pass and 26 are refused.
        session.Pet.Pet.Pet.RenameRemaining = 1;
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { PetNameLengthMin = 2, PetNameLengthMax = 25 });
        string len25 = new('b', 25);
        SendRename(new string('c', 26));
        Assert.That(session.Pet.Pet.Pet.Name, Is.EqualTo("abcdefghijkl"));
        Assert.That(test.TakeSent(), Is.Empty);

        SendRename(len25);
        Assert.That(session.Pet.Pet.Pet.Name, Is.EqualTo(len25));
    }

    // The pet name check (CBanTextChecker::CheckPetName) tests the ban-word and whole-word tables only: a start word
    // does not refuse a name, a ban word inside the name does, and a whole-word entry only refuses the word itself.
    [TestCase("xyzzy", true)]
    [TestCase("a tiny little", true)]
    [TestCase("tit", false)]
    [TestCase("my Tit pal", false)]
    [TestCase("abadword", false)]
    public void Rename_UsesThePetNameBanTables(string name, bool renamed) {
        (TestGameSession test, GameSession session, _, _) = Setup();
        session.Pet!.Pet.Pet = new ItemPet { Name = "Init", RenameRemaining = 5 };
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { PetNameLengthMin = 2, PetNameLengthMax = 25 });
        var handler = new PetHandler {
            BanWordStorage = TestGameSession.BanWordsOfKind((BanWordKind.BanWordAll, "tit"), (BanWordKind.BanWord, "badword"), (BanWordKind.StartWith, "xyz")),
        };

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(4);
            writer.WriteUnicodeString(name);
        }));

        Assert.That(session.Pet.Pet.Pet.Name, Is.EqualTo(renamed ? name : "Init"));
    }

    // Mode 15 (the attack flag) is read and needs no answer; mode 16 for a player that is not in the field has none.
    [Test]
    public void TheAttackFlagAndAViewOfAnAbsentOwner_SendNothing() {
        (TestGameSession test, GameSession session, _, _) = Setup();
        var handler = new PetHandler { BanWordStorage = null! };
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(15);
            writer.WriteBool(true);
        }));
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(16);
            writer.WriteLong(987654321);
            writer.WriteLong(1);
        }));
        Assert.That(test.TakeSent(), Is.Empty);
    }
}
