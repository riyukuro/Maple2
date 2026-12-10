using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// HomeAction 10 (the home OX quiz event) as the host's create dialog drives it: open (2), settings (0), the confirm's
// create (3), and the commands a player outside a stadium may not use. The client's keys name each refusal.
public class HomeActionUgcOxTests {
    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private readonly HomeActionHandler handler = new();

    // The ticket is stored before the start: the session loads its inventory then.
    private void Begin(bool ticket) {
        test = new TestGameSession();
        if (ticket) {
            test.Store(TestGameSession.Metadata(UgcOxRules.TicketItemId, type: 10));
        }
        test.Start();
        var factory = (FieldManager.Factory) RuntimeHelpers.GetUninitializedObject(typeof(FieldManager.Factory));
        typeof(FieldManager.Factory).GetField("ugcOxEvents", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(factory, new ConcurrentDictionary<long, UgcOxEvent>());
        typeof(GameSession).GetField("<FieldFactory>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, factory);
        test.EnterHome();
        session.Currency.Meso = 50000;
        test.TakeSent();
    }

    private void Quiz(byte sub, Action<Maple2.PacketLib.Tools.ByteWriter>? body = null) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(10);
            writer.WriteByte(sub);
            body?.Invoke(writer);
        }));
    }

    private void Settings(long fee, int max, int share) => Quiz(0, writer => {
        writer.WriteLong(fee);
        writer.WriteInt(max);
        writer.WriteInt(share);
    });

    private string[] Sent() => test.TakeSent().Select(Convert.ToHexString).ToArray();

    private static string Hex(Maple2.PacketLib.Tools.ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    [Test]
    public void Open_WithTheTicket_AnswersTheFees() {
        Begin(ticket: true);

        Quiz(2);

        Assert.That(Sent(), Is.EqualTo(new[] { Hex(HomeActionPacket.UgcOxFees(UgcOxRules.Fees)) }));
    }

    [Test]
    public void Open_WithoutTheTicket_RefusesWithTheItemKey() {
        Begin(ticket: false);
        Quiz(2);

        Assert.That(Sent(), Is.EqualTo(new[] { Hex(NoticePacket.Message("s_ugcox_create_fail_item_lack")) }));
    }

    [Test]
    public void Settings_Valid_AsksForTheConfirm() {
        Begin(ticket: true);

        Settings(2000, 20, 50);

        Assert.Multiple(() => {
            Assert.That(session.UgcOxPending, Is.EqualTo(new UgcOxRules.Settings(2000, 20, 50)));
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(HomeActionPacket.UgcOxConfirm(session.PlayerName, 2000, 20, 50)) }));
        });
    }

    [TestCase(1500L, 20, 50, TestName = "Settings_FeeNotInTheDialog_Ignored")]
    [TestCase(2000L, 25, 50, TestName = "Settings_MaxNotInTheDialog_Ignored")]
    [TestCase(2000L, 20, 55, TestName = "Settings_ShareNotInTheDialog_Ignored")]
    public void Settings_Forged_Ignored(long fee, int max, int share) {
        Begin(ticket: true);

        Settings(fee, max, share);

        Assert.Multiple(() => {
            Assert.That(session.UgcOxPending, Is.Null);
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    [Test]
    public void Settings_FeeBeyondTheMeso_RefusesWithTheFeeKey() {
        Begin(ticket: true);
        session.Currency.Meso = 1999;
        test.TakeSent();

        Settings(2000, 20, 50);

        Assert.Multiple(() => {
            Assert.That(session.UgcOxPending, Is.Null);
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(NoticePacket.Message("s_ugcox_create_fail_fee_lack")) }));
        });
    }

    [Test]
    public void Create_WithoutTheConfirmedSettings_Silent() {
        Begin(ticket: true);

        Quiz(3);

        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void Create_AfterTheTicketIsGone_RefusesAndClearsThePending() {
        Begin(ticket: false);
        session.UgcOxPending = new UgcOxRules.Settings(2000, 20, 50);

        Quiz(3);

        Assert.Multiple(() => {
            Assert.That(session.UgcOxPending, Is.Null);
            Assert.That(session.Currency.Meso, Is.EqualTo(50000));
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(NoticePacket.Message("s_ugcox_create_fail_item_lack")) }));
        });
    }

    [Test]
    public void Enter_And_Promote_WithoutAnEvent_Silent() {
        Begin(ticket: false);
        Quiz(5, writer => {
            writer.WriteInt(0);
            writer.WriteInt(0);
        });
        Quiz(1);

        Assert.That(test.TakeSent(), Is.Empty);
    }

    // The host's stadium commands (start, finish, question, answer, wall, resurrect) are the host's, inside its stadium.
    [TestCase((byte) 7)]
    [TestCase((byte) 8)]
    [TestCase((byte) 10)]
    [TestCase((byte) 11)]
    [TestCase((byte) 17)]
    [TestCase((byte) 18)]
    public void StadiumCommands_OutsideAStadium_Ignored(byte sub) {
        Begin(ticket: false);
        Quiz(sub, writer => writer.WriteUnicodeString("q"));

        Assert.That(test.TakeSent(), Is.Empty);
    }

    // The test field stands in for the stadium: the event is set on it by hand, as the factory does.
    private UgcOxEvent Host(long hostCharacterId = -1) {
        var ox = new UgcOxEvent(session.AccountId, hostCharacterId == -1 ? session.CharacterId : hostCharacterId, "host", 2000001,
            new UgcOxRules.Settings(1000, 10, 50));
        session.Field!.SetUgcOx(ox);
        return ox;
    }

    [Test]
    public void Start_WithTooFewEntrants_CancelsTheEvent() {
        Begin(ticket: false);
        UgcOxEvent ox = Host();
        Quiz(7);
        Assert.Multiple(() => {
            Assert.That(ox.Canceled, Is.True);
            Assert.That(ox.Phase, Is.EqualTo(UgcOxPhase.Welcome));
        });
    }

    [Test]
    public void Start_WithEntrants_RunsTheGame() {
        Begin(ticket: false);
        UgcOxEvent ox = Host();
        ox.Enter(11, _ => true);
        ox.Enter(12, _ => true);
        Quiz(7);
        Assert.That(ox.Phase, Is.EqualTo(UgcOxPhase.Running));
    }

    [Test]
    public void Finish_AtTheWelcome_Cancels() {
        Begin(ticket: false);
        UgcOxEvent ox = Host();
        Quiz(8);
        Assert.Multiple(() => {
            Assert.That(ox.Canceled, Is.True);
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    [Test]
    public void Finish_BeforeTheSecondRound_IsRefusedWithTheClientKey() {
        Begin(ticket: false);
        UgcOxEvent ox = Host();
        ox.Enter(11, _ => true);
        ox.Enter(12, _ => true);
        ox.Start();
        ox.NextRound();
        Quiz(8);
        Assert.Multiple(() => {
            Assert.That(ox.Finished, Is.False);
            Assert.That(Sent(), Is.EqualTo(new[] { Hex(NoticePacket.Message("s_ugcox_finish_fail_by_round")) }));
        });
    }

    [Test]
    public void Finish_FromTheSecondRound_EndsAfterTheRound() {
        Begin(ticket: false);
        UgcOxEvent ox = Host();
        ox.Enter(11, _ => true);
        ox.Enter(12, _ => true);
        ox.Start();
        ox.NextRound();
        ox.NextRound();
        Quiz(8);
        Assert.That(ox.Finished, Is.True);
    }

    [Test]
    public void Question_WhileAsked_IsKeptTrimmed() {
        Begin(ticket: false);
        UgcOxEvent ox = Host();
        ox.Enter(11, _ => true);
        ox.Enter(12, _ => true);
        ox.Start();
        ox.SetHostStep(UgcOxHostStep.InputQuiz);
        Quiz(10, writer => writer.WriteUnicodeString("  Is it?  "));
        Assert.That(ox.Question, Is.EqualTo("Is it?"));
    }

    [Test]
    public void Question_WhenNotAsked_Ignored() {
        Begin(ticket: false);
        UgcOxEvent ox = Host();
        Quiz(10, writer => writer.WriteUnicodeString("Is it?"));
        Assert.That(ox.Question, Is.Null);
    }

    [TestCase((byte) 1, true)]
    [TestCase((byte) 0, false)]
    public void Answer_WhileAsked_IsKept(byte value, bool expected) {
        Begin(ticket: false);
        UgcOxEvent ox = Host();
        ox.Enter(11, _ => true);
        ox.Enter(12, _ => true);
        ox.Start();
        ox.SetHostStep(UgcOxHostStep.SelectAnswer);
        Quiz(11, writer => writer.WriteByte(value));
        Assert.That(ox.Answer, Is.EqualTo(expected));
    }

    [Test]
    public void RemoveWall_WhileAnswerAsked_SetsTheFlag() {
        Begin(ticket: false);
        UgcOxEvent ox = Host();
        ox.Enter(11, _ => true);
        ox.Enter(12, _ => true);
        ox.Start();
        ox.SetHostStep(UgcOxHostStep.SelectAnswer);
        Quiz(17);
        Assert.That(ox.WallRemoved, Is.True);
    }

    [TestCase((byte) 9)] // leave: a pause only
    [TestCase((byte) 16)] // judge: the script judges
    [TestCase((byte) 99)] // unknown
    public void HostCommandsWithNoEffect_ChangeNothing(byte sub) {
        Begin(ticket: false);
        UgcOxEvent ox = Host();
        Quiz(sub);
        Assert.Multiple(() => {
            Assert.That(ox.Canceled, Is.False);
            Assert.That(ox.Phase, Is.EqualTo(UgcOxPhase.Welcome));
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    [Test]
    public void StadiumCommands_FromAnotherCharacter_Ignored() {
        Begin(ticket: false);
        UgcOxEvent ox = Host(session.CharacterId + 1);
        Quiz(8);
        Quiz(7);
        Assert.That(ox.Canceled, Is.False);
    }

    // The event listed on the factory with the home field standing in for its stadium room, as CreateUgcOxStadium
    // leaves it (the stadium map itself needs its navmesh file).
    private UgcOxEvent Listed() {
        FieldManager home = session.Field!;
        var ox = new UgcOxEvent(session.AccountId, session.CharacterId, session.PlayerName, home.MapId, new UgcOxRules.Settings(2000, 20, 50)) {
            StadiumRoomId = home.RoomId,
            HomePortalId = 7,
        };
        home.SetUgcOx(ox);
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic;
        var rooms = new ConcurrentDictionary<int, ConcurrentDictionary<int, FieldManager>>();
        rooms[UgcOxRules.StadiumMapId] = new ConcurrentDictionary<int, FieldManager> { [home.RoomId] = home };
        typeof(FieldManager.Factory).GetField("fields", any)!.SetValue(session.FieldFactory, rooms);
        typeof(FieldManager.Factory).GetField("logger", any)!.SetValue(session.FieldFactory, Serilog.Log.Logger);
        typeof(FieldManager.Factory).GetField("homes", any)!.SetValue(session.FieldFactory,
            new ConcurrentDictionary<long, HomeFieldManager> { [session.AccountId] = (HomeFieldManager) home });
        var events = (ConcurrentDictionary<long, UgcOxEvent>) typeof(FieldManager.Factory).GetField("ugcOxEvents", any)!.GetValue(session.FieldFactory)!;
        events[ox.HostAccountId] = ox;
        return ox;
    }

    // c2s 5, the stadium portal in the host's home: the move box with the event's terms.
    [Test]
    public void Enter_WithTheHostsEvent_AnswersTheMoveBox() {
        Begin(ticket: false);
        UgcOxEvent ox = Listed();

        Quiz(5, writer => {
            writer.WriteInt(0);
            writer.WriteInt(0);
        });

        Assert.That(Sent(), Is.EqualTo(new[] {
            Hex(HomeActionPacket.UgcOxMove(ox.HomeMapId, 7, session.AccountId, session.PlayerName, 2000, 20, 50)),
        }));
    }

    // An event canceled at its start (no entrants) is taken off the list: the portal answers nothing.
    [Test]
    public void Enter_AfterTheEventWasCanceled_Silent() {
        Begin(ticket: false);
        UgcOxEvent ox = Listed();
        Assert.That(ox.Start(), Is.False);

        Quiz(5, writer => {
            writer.WriteInt(0);
            writer.WriteInt(0);
        });

        Assert.That(test.TakeSent(), Is.Empty);
    }

    // c2s 1: a promote counts once and answers the count; one again within the cooldown is not counted.
    [Test]
    public void Promote_CountsOnceWithinTheCooldown() {
        Begin(ticket: false);
        UgcOxEvent ox = Listed();

        Quiz(1);
        Assert.That(ox.PromoteCount, Is.EqualTo(1));
        Assert.That(test.TakeSentOps(), Does.Contain(SendOp.HomeAction));

        Quiz(1);
        Assert.That(ox.PromoteCount, Is.EqualTo(1));
        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.HomeAction }));
    }

    // c2s 1 on the instanced-content Game server: a home there is no channel's, so the promote line goes through the
    // World to the channel the host came from, and the players of that channel on the instanced server (the host in
    // the home) get it from there. Before, it went only to the sessions of the instanced server. It flips a static of
    // the server, so it runs alone.
    [Test]
    [NonParallelizable]
    public void Promote_OnTheInstancedGame_GoesToTheHostsChannel() {
        Begin(ticket: false);
        Listed();
        session.Player.Value.Character.ReturnChannel = 3;
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic;
        object server = typeof(GameSession).GetField("server", any)!.GetValue(session)!;
        var sessions = (ConcurrentDictionary<long, GameSession>) typeof(GameServer).GetField("sessions", any)!.GetValue(server)!;
        sessions[session.CharacterId] = session;
        FieldInfo instanced = typeof(GameServer).GetField("_instancedContent", BindingFlags.NonPublic | BindingFlags.Static)!;
        object? before = instanced.GetValue(null);
        instanced.SetValue(null, true);
        try {
            Quiz(1);
        } finally {
            instanced.SetValue(null, before);
        }

        Assert.That(test.World.Chats, Has.Count.EqualTo(1));
        ChatRequest request = test.World.Chats[0];
        Assert.Multiple(() => {
            Assert.That(request.ChatCase.ToString(), Is.EqualTo("UgcEvent"));
            Assert.That(request.CharacterId, Is.EqualTo(session.CharacterId));
            Assert.That(request.Name, Is.EqualTo(session.PlayerName));
            Assert.That(request.Message, Is.EqualTo($"{session.PlayerName}'s OX Quiz,0,0,2000,20,50"));
            Assert.That(request.UgcEvent.TargetChannel, Is.EqualTo(3));
        });
        string line = Hex(ChatPacket.Message(session.AccountId, session.CharacterId, session.PlayerName, ChatType.UgcEvent,
            $"{session.PlayerName}'s OX Quiz,0,0,2000,20,50"));
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.UserChat).Select(Convert.ToHexString),
            Is.EqualTo(new[] { line }));
    }

    // c2s 1 on a channel: the line stays on this server, the World is not asked.
    [Test]
    public void Promote_OnAChannel_StaysOnThisServer() {
        Begin(ticket: false);
        Listed();
        session.Player.Value.Character.ReturnChannel = 3;

        Quiz(1);

        Assert.That(test.World.Chats, Is.Empty);
    }

    // c2s 18: while the rounds run, an entrant off the stage (box 105) is put back at the stage portal, with a new sync
    // number; the host who pressed it stays; before the start nothing moves.
    [Test]
    public void Resurrect_PutsTheFallenEntrantBackOnTheStage() {
        Begin(ticket: false);
        UgcOxEvent ox = Host();
        FieldManager field = session.Field!;
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var stage = new TriggerBox(new Ms2TriggerBox(new Vector3(-300, 150, 1200), new Vector3(2400, 1200, 600), 105, true));
        var objects = (TriggerCollection) RuntimeHelpers.GetUninitializedObject(typeof(TriggerCollection));
        typeof(TriggerCollection).GetField(nameof(TriggerCollection.Boxes), any)!.SetValue(objects, new Dictionary<int, TriggerBox> { [105] = stage });
        typeof(FieldManager).GetField(nameof(FieldManager.TriggerObjects), any)!.SetValue(field, objects);
        var portals = new Dictionary<int, Portal> {
            [1] = new Portal(1, 0, 0, default, default, new Vector3(-300, 150, 1050), new Vector3(0, 0, 180), new Vector3(200, 200, 250), 0, 300,
                false, false, false, new Vector3(0, 0, 100), "0", "0"),
        };
        // The test field has no map data: its entities are an empty record with the stadium's portal.
        var entities = (MapEntityMetadata) RuntimeHelpers.GetUninitializedObject(typeof(MapEntityMetadata));
        typeof(MapEntityMetadata).GetField("<Portals>k__BackingField", any)!.SetValue(entities, portals);
        typeof(FieldManager).GetField("<Entities>k__BackingField", any)!.SetValue(field, entities);
        typeof(Actor<Player>).GetField("<Field>k__BackingField", any)!.SetValue(session.Player, field);

        var other = new TestGameSession(test.Options);
        other.Start();
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", any)!.SetValue(other.Session.Player, 2);
        other.Session.Field = field;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", any)!.SetValue(other.Session.Player, field);
        var spectator = new Vector3(-300, -1050, 1050);
        other.Session.Player.Position = spectator;
        field.Players[2] = other.Session.Player;
        session.Player.Position = spectator;
        ox.Enter(other.Session.CharacterId, _ => true);
        ox.Enter(other.Session.CharacterId + 1000, _ => true);
        other.TakeSent();
        test.TakeSent();

        Quiz(18);
        Assert.That(other.Session.Player.Position, Is.EqualTo(spectator), "before the start");
        Assert.That(other.TakeSent(), Is.Empty);

        Assert.That(ox.Start(), Is.True);
        Quiz(18);
        Assert.Multiple(() => {
            Assert.That(stage.Contains(other.Session.Player.Position), Is.True, $"the entrant stands at {other.Session.Player.Position}");
            Assert.That(other.TakeSentOps(), Is.EqualTo(new[] { SendOp.UserMoveByPortal, SendOp.SyncNumber }));
            Assert.That(session.Player.Position, Is.EqualTo(spectator), "the host stays");
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    // Without the stadium's boxes (another map's trigger set) the resurrect does nothing.
    [Test]
    public void Resurrect_WithoutTheBoxes_DoesNothing() {
        Begin(ticket: false);
        UgcOxEvent ox = Host();
        ox.Enter(11, _ => true);
        ox.Enter(12, _ => true);
        Assert.That(ox.Start(), Is.True);
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var objects = (TriggerCollection) RuntimeHelpers.GetUninitializedObject(typeof(TriggerCollection));
        typeof(TriggerCollection).GetField(nameof(TriggerCollection.Boxes), any)!.SetValue(objects, new Dictionary<int, TriggerBox>());
        typeof(FieldManager).GetField(nameof(FieldManager.TriggerObjects), any)!.SetValue(session.Field!, objects);

        Quiz(18);

        Assert.That(test.TakeSent(), Is.Empty);
    }
}
