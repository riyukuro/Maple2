using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A home's pvp row forbids a summon (MyPC::FUN_14152aa90, s_ugcmap_fun_pvp_ffa_forbiden_summon_pet): the pet the player
// left the last field with stays away there, and a pet out when the row comes to stop its owner is put away.
public class HomePvpPetTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int PetId = 60000001;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Item pet = null!;

    // The session stands in its own home (pets allowed) whose pvp row is enabled at the setting given.
    private void InHome(HomePermissionSetting? pvp) {
        test = new TestGameSession();
        pet = StorePet(test);
        test.Start();
        session.Player.Value.Character.Level = 10;
        session.Housing.InitNewHome("home", null);
        test.EnterHome();
        typeof(FieldManager).GetField(nameof(FieldManager.Metadata))!.SetValue(session.Field, session.Field!.Metadata with {
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
        });
        if (pvp != null) {
            session.Player.Value.Home.Permissions[HomePermission.Pvp] = pvp.Value;
        }
        test.TakeSent();
    }

    // A pet item in the bag and the tables a stat rebuild reads; before the session starts.
    internal static Item StorePet(TestGameSession test) {
        ItemMetadata petData = TestGameSession.Metadata(PetId, type: 11, slotMax: 1);
        Item item = test.Store(petData with { Property = petData.Property with { PetId = PetId } });
        test.SetTable(new SetItemTable(new Dictionary<int, SetItemTable.Entry>()));
        test.SetServerTable(new EnchantOptionTable(new Dictionary<int, EnchantOptionMetadata>()));
        return item;
    }

    // Whole stat rebuilds for the session (the dismissal rebuilds the owner's stats).
    internal static void WithStats(GameSession session) {
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(session.Player, session.Field);
        session.Ride = new RideManager(session);
        Character character = session.Player.Value.Character;
        var levels = new Dictionary<short, IReadOnlyDictionary<BasicAttribute, long>> {
            [character.Level] = new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 1000 },
        };
        session.Stats = new StatsManager(session.Player, new UserStatTable(new Dictionary<JobCode, IReadOnlyDictionary<short, IReadOnlyDictionary<BasicAttribute, long>>> {
            [character.Job.Code()] = levels,
        }));
        typeof(ConfigManager).GetField("session", Any)!.SetValue(session.Config, session);
        typeof(ConfigManager).GetField("statAttributes", Any)!.SetValue(session.Config, new StatAttributes(new Dictionary<string, int>()));
        session.Stats.Refresh();
    }

    // The pet is out in the session's field.
    internal static PetManager Summoned(GameSession session, Item pet) {
        var fieldPet = (FieldPet) RuntimeHelpers.GetUninitializedObject(typeof(FieldPet));
        typeof(FieldPet).GetField(nameof(FieldPet.Pet), Any)!.SetValue(fieldPet, session.Item.Inventory.Get(pet.Uid)!);
        var manager = (PetManager) RuntimeHelpers.GetUninitializedObject(typeof(PetManager));
        typeof(PetManager).GetField("session", Any)!.SetValue(manager, session);
        typeof(PetManager).GetField("pet", Any)!.SetValue(manager, fieldPet);
        typeof(PetManager).GetField("items", Any)!.SetValue(manager, new ItemCollection(0));
        typeof(PetManager).GetField("config", Any)!.SetValue(manager, new PetConfig());
        session.Pet = manager;
        // The test field is built without its object tables; the pet's removal looks in this one.
        typeof(FieldManager).GetField("<Pets>k__BackingField", Any)!.SetValue(session.Field, new ConcurrentDictionary<int, FieldPet>());
        return manager;
    }

    private void LeftWithPet() => typeof(GameSession).GetField("resummonPetUid", Any)!.SetValue(session, pet.Uid);
    private long ResummonUid => (long) typeof(GameSession).GetField("resummonPetUid", Any)!.GetValue(session)!;

    private static string Hex(Maple2.PacketLib.Tools.ByteWriter packet) => System.Convert.ToHexString(packet.ToArray());

    // The row stops everyone (setting 0): the entry keeps the pet away for the next field and tells the client so.
    [Test]
    public void AnEntryIntoAPvpHome_KeepsThePetAway() {
        InHome(HomePermissionSetting.None);
        LeftWithPet();

        session.ResummonPet();

        Assert.Multiple(() => {
            Assert.That(ResummonUid, Is.EqualTo(pet.Uid));
            Assert.That(test.TakeSent().Select(System.Convert.ToHexString),
                Does.Contain(Hex(PetPacket.UnSummon(session.Player.ObjectId, pet.Uid))));
        });
    }

    // The owner sets the row to stop everyone, the owner too: the owner's pet is put away with its stats.
    [Test]
    public void TheRowSetToStopTheOwner_DismissesTheOwnersPet() {
        InHome(HomePermissionSetting.Self);
        WithStats(session);
        Summoned(session, pet);

        SetPvpRow(HomePermissionSetting.None);

        Assert.That(session.Pet, Is.Null);
    }

    // A row that leaves the owner free (setting 1, everyone but the owner) keeps the owner's pet out.
    [Test]
    public void TheRowThatSparesTheOwner_KeepsTheOwnersPet() {
        InHome(HomePermissionSetting.Party);
        WithStats(session);
        PetManager summoned = Summoned(session, pet);

        SetPvpRow(HomePermissionSetting.Self);

        Assert.That(session.Pet, Is.SameAs(summoned));
    }

    // RequestCube 43 from the owner.
    private void SetPvpRow(HomePermissionSetting setting) {
        new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(43);
            writer.WriteByte((byte) HomePermission.Pvp);
            writer.WriteByte((byte) setting);
        }));
    }
}
