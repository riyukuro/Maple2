using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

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

    // RequestMoveField 0 carries two strings (MyPC::SendRequestMoveFieldMode0, mypc.cpp:3143-3159, writes strPwd then
    // strA): the home password box's answer is the first (mypc.cpp:958-959), a portal's own password box's the second
    // (actionkeyobject.cpp:1160). Only the second was read, so a code in the first was always refused.
    [TestCase(TestPortalCode, "", false)]
    [TestCase("", TestPortalCode, false)]
    [TestCase("", WrongPortalCode, true)]
    [TestCase(WrongPortalCode, "", true)]
    public void ThePasswordIsReadFromEitherString(string first, string second, bool refused) {
        // The dungeon lobby portal: past the password it is refused outside a dungeon with no answer, so a matched code
        // sends nothing and a wrong one the notice.
        FieldPortal portal = StartWithPortal(PortalType.DungeonReturnToLobby);
        portal.Password =
            TestPortalCode;
        test.Session.Player.Position = Vector3.Zero;

        new MoveFieldHandler().Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteInt(Field.MapId);
            writer.WriteInt(2);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteUnicodeString(first);
            writer.WriteUnicodeString(second);
        }));

        Assert.That(test.TakeSentOps().Contains(SendOp.Notice), Is.EqualTo(refused));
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

    // A quest's portal to another map is used up by the move, not by the try: a refused move (here: a map the played
    // client lacks) leaves it. Before, it was removed first, and the quest's map could not be reached any more.
    [Test]
    public void AQuestPortalWhoseMoveIsRefused_Stays() {
        StartWithPortal(PortalType.Field);
        MapMetadata target = TestGameSession.Map(2000901);
        test.AddMap(target with {
            Property = target.Property with { NotInPlayedClient = true },
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
        });
        var questPortal = new FieldQuestPortal(test.Session.Player, Field, 900, new Portal(900, 2000901, 1, PortalType.Quest,
            PortalActionType.Interact, Vector3.Zero, Vector3.Zero, new Vector3(100, 100, 100), 0, 0, true, false, true));
        var portals = (System.Collections.IDictionary) typeof(FieldManager).GetField("fieldPortals", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Field)!;
        portals[900] = questPortal;
        test.Session.Player.Position = Vector3.Zero;

        Field.UsePortal(test.Session, 900, "");

        Assert.That(test.Session.Field, Is.SameAs(Field));
        Assert.That(Field.TryGetPortal(900, out _), Is.True);
    }

    // The move to the quest's map can be a move to another server: it uses the portal up as well, and a refused one
    // leaves it. Before, the portal stayed in the field after the player had gone.
    [TestCase(false)]
    [TestCase(true)]
    public void AQuestPortalToAnotherServer_GoesWithTheMove(bool refused) {
        Start();
        test.EnterMovingOut(TestGameSession.Map(2000001));
        test.AddMap(TestGameSession.Map(2000901) with {
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true),
        });
        FieldManager field = test.Session.Field!;
        FieldInfo portals = typeof(FieldManager).GetField("fieldPortals", BindingFlags.Instance | BindingFlags.NonPublic)!;
        portals.SetValue(field, System.Activator.CreateInstance(portals.FieldType));
        ((System.Collections.IDictionary) portals.GetValue(field)!)[900] = new FieldQuestPortal(test.Session.Player, field, 900,
            new Portal(900, 2000901, 1, PortalType.Quest, PortalActionType.Interact, Vector3.Zero, Vector3.Zero,
                new Vector3(100, 100, 100), 0, 0, true, false, true));
        test.Session.Player.Position = Vector3.Zero;
        test.Session.State = SessionState.Connected;
        if (refused) {
            test.World.MoveAddress = "";
        }

        field.UsePortal(test.Session, 900, "");

        Assert.That(test.World.Moves, Has.Count.EqualTo(1));
        Assert.That(field.TryGetPortal(900, out _), Is.EqualTo(refused));
    }
}
