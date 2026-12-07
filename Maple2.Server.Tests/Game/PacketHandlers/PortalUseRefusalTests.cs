using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The refusals of a portal use (FieldManager.UsePortal) that leave the player where it is: a portal the field does
// not have, a wrong password (answered with the alert notice), and the dungeon lobby portal outside a dungeon. The
// portals and the target field are made up.
public class PortalUseRefusalTests : TriggerTestBase {
    private const string TestPortalCode = "test-code";
    private const string WrongPortalCode = "wrong-code";

    private FieldPortal StartWithPortal(PortalType type) {
        Start();
        FieldInfo portals = typeof(FieldManager).GetField("fieldPortals", BindingFlags.Instance | BindingFlags.NonPublic)!;
        portals.SetValue(Field, System.Activator.CreateInstance(portals.FieldType));
        FieldPortal portal = Field.SpawnPortal(new Portal(2, 2000901, 1, type, PortalActionType.Interact, Vector3.Zero, Vector3.Zero,
            new Vector3(100, 100, 100), 0, 0, true, true, true));
        test.TakeSent();
        return portal;
    }

    [Test]
    public void APortalTheFieldLacks_IsRefusedWithNoAnswer() {
        StartWithPortal(PortalType.Field);

        Assert.That(Field.UsePortal(test.Session, 77, ""), Is.False);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void AWrongPassword_IsAnsweredWithTheNoticeOnly() {
        FieldPortal portal = StartWithPortal(PortalType.Field);
        portal.Password = TestPortalCode;

        Assert.That(Field.UsePortal(test.Session, 2, WrongPortalCode), Is.False);

        Assert.That(test.TakeSent(), Has.Count.EqualTo(1));
        Assert.That(test.Session.Field, Is.SameAs(Field));
    }

    // A quest's summoned portal is sent only to its owner (FieldManager.State, PortalPacket.Add to the owner): another
    // player's use is refused and the portal stays. Before, the other player went into the quest map and the owner's
    // portal was removed.
    [Test]
    public void AnotherPlayersQuestPortal_IsRefusedAndKept() {
        StartWithPortal(PortalType.Field);
        var questPortal = new FieldQuestPortal(test.Session.Player, Field, 900, new Portal(900, 2000901, 1, PortalType.Quest,
            PortalActionType.Interact, Vector3.Zero, Vector3.Zero, new Vector3(100, 100, 100), 0, 0, true, false, true));
        var portals = (System.Collections.IDictionary) typeof(FieldManager).GetField("fieldPortals", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Field)!;
        portals[900] = questPortal;
        TestGameSession other = SecondPlayer();

        Assert.Multiple(() => {
            Assert.That(Field.UsePortal(other.Session, 900, ""), Is.False);
            Assert.That(Field.TryGetPortal(900, out _), Is.True);
            Assert.That(other.Session.Field, Is.SameAs(Field));
        });
    }

    [Test]
    public void TheDungeonLobbyPortalOutsideADungeon_IsRefused() {
        StartWithPortal(PortalType.DungeonReturnToLobby);

        Assert.That(Field.UsePortal(test.Session, 2, ""), Is.False);
        Assert.That(test.TakeSent(), Is.Empty);
    }
}
