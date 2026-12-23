using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// NpcTalk 1 talks only to an npc within the client's talk reach (MyPC::FindTalkableNpc, mypc.cpp:2827): the
// TalkableDistance constant (400 when it is not loaded) plus the npc's capsule radius (worldservice_1.cpp:6438), plus
// the server's one block of slack. A talk from further away opened the npc's talk, shop or quest from anywhere in the
// field; it now gets no answer. The npc id is made up.
public class NpcTalkReachTests {
    private const int Npc = 11900001, ObjectId = 70;
    private const float Radius = 50f;

    private static (TestGameSession Test, GameSession Session) Start(float distance, int kind = 0) {
        var test = new TestGameSession();
        test.Register(new ScriptMetadata(Npc, ScriptType.Npc, new Dictionary<int, ScriptState> {
            [10] = new(10, ScriptStateType.Script, true, null, [new CinematicContent("", NpcTalkButton.None, 0, [], [])]),
        }));
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>>()));
        test.SetTable(new QuestMaskNpcTable(new Dictionary<int, IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>>()));
        GameSession session = test.Start();
        session.Player.Position = Vector3.Zero;
        test.TakeSent();

        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var basic = new NpcMetadataBasic(0, 0, 0, kind, 0, 0, 0, 1, 0, false, 0, 0, 0, 0, [], [], 0);
        var property = new NpcMetadataProperty([], new NpcMetadataCapsule(Radius, 100), null);
        var metadata = new NpcMetadata(Npc, "npc", "", null!, null!, basic, null!, null!, property, null!, null!, null!, null, null!);
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", any)!.SetValue(npc, new Npc(metadata, null));
        typeof(Actor<Npc>).GetField("<Transform>k__BackingField", any)!.SetValue(npc, new Transform());
        typeof(FieldNpc).GetField(nameof(FieldNpc.SpawnAnimation), any)!.SetValue(npc, "spawn");
        npc.Position = new Vector3(distance, 0, 0);
        session.Field!.Npcs[ObjectId] = npc;
        return (test, session);
    }

    private static List<byte[]> Talk(TestGameSession test, GameSession session) {
        var handler = new NpcTalkHandler { NpcMetadata = null!, ScriptMetadata = null!, ServerTableMetadata = test.ServerTableMetadata };
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteInt(ObjectId);
        }));
        return test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.NpcTalk).ToList();
    }

    // 400 + 50 radius + 150 slack = 600: a talk at 590 (past 400 + slack, inside only with the radius) starts.
    [Test]
    public void WithinReach_Talks() {
        (TestGameSession test, GameSession session) = Start(590);
        Assert.Multiple(() => {
            Assert.That(Talk(test, session), Is.Not.Empty);
            Assert.That(session.NpcScript?.State?.Id, Is.EqualTo(10));
        });
    }

    [Test]
    public void OutOfReach_GetsNoAnswer() {
        (TestGameSession test, GameSession session) = Start(2000);
        Assert.Multiple(() => {
            Assert.That(Talk(test, session), Is.Empty);
            Assert.That(session.NpcScript, Is.Null);
        });
    }

    // The client opens a talk only from player states 1, 2, 0xb, 0xf and 0x21 (UITalkManager::FUN_141b1fcf0), none
    // of them dead: a dead player's talk, even within reach, gets no answer.
    [Test]
    public void ADeadPlayer_GetsNoAnswer() {
        (TestGameSession test, GameSession session) = Start(100);
        typeof(FieldPlayer).GetField("isDead", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Player, true);
        Assert.Multiple(() => {
            Assert.That(Talk(test, session), Is.Empty);
            Assert.That(session.NpcScript, Is.Null);
        });
    }

    private static void Continue(TestGameSession test, GameSession session) {
        var handler = new NpcTalkHandler { NpcMetadata = null!, ScriptMetadata = null!, ServerTableMetadata = test.ServerTableMetadata };
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteInt(0);
        }));
    }

    // The talk goes on up to the talk reach, its slack and the margin: 600 + 900 = 1500.
    [TestCase(1490, false)]
    [TestCase(1510, true)]
    public void ThePlayerWalksAway_EndsTheTalk(float distance, bool ends) {
        (TestGameSession test, GameSession session) = Start(0);
        Talk(test, session);
        NpcScriptManager talk = session.NpcScript!;
        session.Player.Position = new Vector3(distance, 0, 0);

        Assert.That(talk.Place!.Left(session.Player), Is.EqualTo(ends));
        if (!ends) {
            return;
        }
        Continue(test, session);
        List<byte[]> sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.NpcTalk).ToList();
        Assert.Multiple(() => {
            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(sent[0][2], Is.EqualTo(0)); // Close
            Assert.That(session.NpcScript, Is.Null);
        });
    }

    // Another player's close lets the npc walk on while this player still reads: not walked away.
    [Test]
    public void TheNpcWalksOn_KeepsTheTalk() {
        (TestGameSession test, GameSession session) = Start(0);
        Talk(test, session);
        session.Field!.Npcs[ObjectId].Position = new Vector3(5000, 0, 0);
        Assert.That(session.NpcScript!.Place!.Left(session.Player), Is.False);
    }

    // The server moved the player during the talk (a talk's function, a trigger): the talk goes on.
    [Test]
    public void TheServerMovesThePlayer_KeepsTheTalk() {
        (TestGameSession test, GameSession session) = Start(0);
        Talk(test, session);
        session.Player.ServerMoved(1000);
        session.Player.Position = new Vector3(5000, 0, 0);
        Assert.That(session.NpcScript!.Place!.Left(session.Player), Is.False);
    }

    // A trigger's talk (talk_npc) is with every player of the field, wherever they stand.
    [Test]
    public void ATalkTheServerStarted_HasNoReach() {
        (_, GameSession session) = Start(5000);
        NpcTalkHandler.BeginTalk(session, session.Field!.Npcs[ObjectId]);
        Assert.Multiple(() => {
            Assert.That(session.NpcScript, Is.Not.Null);
            Assert.That(session.NpcScript?.Place, Is.Null);
        });
    }

    [Test]
    public void LogOnly_KeepsTheTalk() {
        (TestGameSession test, GameSession session) = Start(0);
        Talk(test, session);
        session.Player.Position = new Vector3(5000, 0, 0);
        ProgressCheckMode mode = ProgressCheckSetting.Mode;
        ProgressCheckSetting.Mode = ProgressCheckMode.LogOnly;
        try {
            Assert.That(session.Progress.Refuses(session, ProgressCheck.TalkReach, "test"), Is.False);
        } finally {
            ProgressCheckSetting.Mode = mode;
        }
    }

    // The storage a bank npc opened answers an error away from the npc, keeps the item, and works again back at it.
    [Test]
    public void ABankNpcsStorage_IsUsedAtTheNpc() {
        (TestGameSession test, GameSession session) = Start(0, kind: 2);
        Talk(test, session);
        Assert.That(session.BankPlace, Is.Not.Null);
        Storage(session, 12);
        Assert.That(session.Storage, Is.Not.Null);
        test.TakeSent();

        session.Player.Position = new Vector3(5000, 0, 0);
        Storage(session, 8);
        List<byte[]> away = test.TakeSent();
        session.Player.Position = Vector3.Zero;
        Storage(session, 8);
        List<byte[]> back = test.TakeSent();
        Assert.Multiple(() => {
            Assert.That(away, Has.Count.EqualTo(1));
            Assert.That(away[0][2], Is.EqualTo(16)); // Error
            Assert.That(back.Where(packet => TestGameSession.Op(packet) == SendOp.StorageInventory).Any(packet => packet[2] == 16), Is.False);
            Assert.That(session.Storage, Is.Not.Null);
        });

        // The bank pass (or the home bank) opens it with no place.
        session.Player.Position = new Vector3(5000, 0, 0);
        session.BankOpened = true;
        Storage(session, 8);
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.StorageInventory).Any(packet => packet[2] == 16), Is.False);
    }

    // The place goes with the field: it holds the player and the npc of the field that was left.
    [Test]
    public void LeavingTheField_ForgetsTheBankNpcsPlace() {
        (TestGameSession test, GameSession session) = Start(0, kind: 2);
        Talk(test, session);
        Assert.That(session.BankPlace, Is.Not.Null);

        // What the leave clears that the test session is made without; the field's own removal is not under test.
        typeof(GameSession).GetField(nameof(GameSession.ItemLockStaging))!.SetValue(session, new long[18]);
        typeof(GameSession).GetField(nameof(GameSession.DismantleStaging))!.SetValue(session, new (long Uid, int Amount)[100]);
        session.Field = null;
        typeof(GameSession).GetMethod("LeaveField", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, null);
        Assert.That(session.BankPlace, Is.Null);
    }

    private static void Storage(GameSession session, byte command) => new StorageInventoryHandler().Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(command);
        writer.WriteLong(0);
    }));

    [Test]
    public void Reach_IsTheConstantPlusTheRadius() {
        Assert.Multiple(() => {
            Assert.That(Maple2.Model.Validators.InteractRules.TalkReach(0, Radius), Is.EqualTo(450f));
            Assert.That(Maple2.Model.Validators.InteractRules.TalkReach(150, Radius), Is.EqualTo(200f));
        });
    }
}
