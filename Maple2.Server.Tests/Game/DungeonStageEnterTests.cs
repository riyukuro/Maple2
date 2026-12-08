using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// The original server sends RoomStageDungeon(0) -> [DungeonMission(0)] -> DungeonReviveCount right after
// RequestFieldEnter (before ResponseFieldEnter / EnterField), once when entering the first non-lobby dungeon field,
// never in the lobby and never repeated when moving between stage maps of the same dungeon room.
public class DungeonStageEnterTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int RoomId = 20014002;
    private const int LobbyMapId = 50000001;
    private const int Stage1MapId = 2000311;
    private const int Stage2MapId = 2000312;

    private TestGameSession test = null!;
    private DungeonFieldManager lobby = null!;
    private DungeonFieldManager stage1 = null!;
    private DungeonFieldManager stage2 = null!;

    private void SetupRoom(bool withMissions) {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(RoomId, LobbyMapId) with {
            FieldIds = [Stage1MapId, Stage2MapId],
            PartyMissions = withMissions ? [1] : [],
        };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [RoomId] = room }));
        test.SetTable(new DungeonMissionTable(new Dictionary<int, DungeonMissionMetadata> {
            [1] = new(1, DungeonMissionType.PlayTime, [], 600, 350, 1, false),
        }));
        test.Start();
        test.EnterDungeon(room);
        lobby = (DungeonFieldManager) test.Session.Field!;
        SetInstanceType(lobby, InstanceType.DungeonLobby);
        stage1 = test.AddRoomField(Stage1MapId);
        SetInstanceType(stage1, InstanceType.none);
        stage2 = test.AddRoomField(Stage2MapId);
        SetInstanceType(stage2, InstanceType.none);
        if (withMissions) {
            DungeonManager.FillMissions(test.Session.Dungeon.UserRecord!, room.PartyMissions, room.UserMissions,
                test.TableMetadata.DungeonMissionTable.Missions);
        }
        MoveTo(lobby);
        test.TakeSent();
    }

    private static void SetInstanceType(FieldManager field, InstanceType type) {
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(field,
            new InstanceFieldMetadata(field.MapId, type, 0, false, 0, false, 0, 0, 0, 0));
    }

    private void MoveTo(DungeonFieldManager field) {
        test.Session.Field = field;
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, field);
    }

    [Test]
    public void Lobby_SendsDungeonWaitingOnlyAndNoReviveCount() {
        SetupRoom(withMissions: true);

        test.Session.SendFieldEnter(true);
        List<SendOp> preLoad = test.TakeSentOps();
        test.Session.Dungeon.LoadField();
        List<SendOp> postLoad = test.TakeSentOps();

        Assert.That(preLoad, Is.EqualTo(new[] { SendOp.RequestFieldEnter }));
        Assert.That(postLoad, Is.EqualTo(new[] { SendOp.DungeonWaiting }));
    }

    [Test]
    public void FirstStageEnter_SendsStageMissionReviveBurstBeforeLoadAndNotAgainOnSecondStage() {
        SetupRoom(withMissions: true);

        // Stage 1: pre-load burst right after RequestFieldEnter; post-load LoadField sends nothing.
        MoveTo(stage1);
        test.Session.SendFieldEnter(true);
        List<byte[]> stage1Pre = test.TakeSent();
        test.Session.Dungeon.LoadField();
        List<SendOp> stage1Post = test.TakeSentOps();

        Assert.That(stage1Pre.Select(TestGameSession.Op).ToArray(), Is.EqualTo(new[] {
            SendOp.RequestFieldEnter,
            SendOp.RoomStageDungeon,
            SendOp.DungeonMission,
            SendOp.DungeonReviveCount,
        }));
        Assert.That(stage1Pre[1][2], Is.EqualTo(0)); // RoomStageDungeon mode 0
        Assert.That(stage1Pre[2][2], Is.EqualTo(0)); // DungeonMission mode 0
        Assert.That(new ByteReader(stage1Pre[3], 2).ReadInt(), Is.EqualTo(0));
        Assert.That(stage1Post, Is.Empty);

        // Stage 2: only RequestFieldEnter; no duplicate stage/mission/revive burst.
        MoveTo(stage2);
        test.Session.SendFieldEnter(true);
        List<SendOp> stage2Pre = test.TakeSentOps();
        test.Session.Dungeon.LoadField();
        List<SendOp> stage2Post = test.TakeSentOps();

        Assert.That(stage2Pre, Is.EqualTo(new[] { SendOp.RequestFieldEnter }));
        Assert.That(stage2Post, Is.Empty);
    }

    [Test]
    public void FirstStageEnter_WithoutMissions_OmitsDungeonMissionPacket() {
        SetupRoom(withMissions: false);

        MoveTo(stage1);
        test.Session.SendFieldEnter(true);
        List<SendOp> preLoad = test.TakeSentOps();
        test.Session.Dungeon.LoadField();
        List<SendOp> postLoad = test.TakeSentOps();

        Assert.That(preLoad, Is.EqualTo(new[] {
            SendOp.RequestFieldEnter,
            SendOp.RoomStageDungeon,
            SendOp.DungeonReviveCount,
        }));
        Assert.That(postLoad, Is.Empty);
    }

    [Test]
    public void ReturningToLobbyAndReenteringStage_ResetsAndSendsBurstAgainWithCurrentReviveCount() {
        SetupRoom(withMissions: true);

        MoveTo(stage1);
        test.Session.SendFieldEnter(true);
        test.TakeSent();

        test.Session.Dungeon.UserRecord!.RevivalCount = 2;
        test.Session.Dungeon.LeaveStage();
        List<SendOp> leaveOps = test.TakeSentOps();
        Assert.That(leaveOps, Is.EqualTo(new[] { SendOp.RoomStageDungeon }));

        // Back in stage 1 after LeaveStage: burst is sent again carrying the preserved revive count.
        test.Session.SendFieldEnter(true);
        List<byte[]> reenter = test.TakeSent();
        Assert.That(reenter.Select(TestGameSession.Op).ToArray(), Is.EqualTo(new[] {
            SendOp.RequestFieldEnter,
            SendOp.RoomStageDungeon,
            SendOp.DungeonMission,
            SendOp.DungeonReviveCount,
        }));
        Assert.That(new ByteReader(reenter[3], 2).ReadInt(), Is.EqualTo(2));
    }

    [Test]
    public void SecondStage_WithGiveUpEnabledOrEndedRoom_SyncsFlagAndStageWithoutRecreatingStage() {
        SetupRoom(withMissions: true);

        // Enter stage 1 with GiveUpEnabled = false and active room.
        MoveTo(stage1);
        test.Session.SendFieldEnter(true);
        test.TakeSent();

        // While in transit to stage 2, stage 2 enables give-up and the room reaches Clear.
        stage2.GiveUpEnabled = true;
        lobby.DungeonRoomRecord.State = DungeonState.Clear;
        MoveTo(stage2);
        test.Session.SendFieldEnter(true);
        List<byte[]> stage2Pre = test.TakeSent();

        Assert.That(stage2Pre.Select(TestGameSession.Op).ToArray(), Is.EqualTo(new[] {
            SendOp.RequestFieldEnter,
            SendOp.DungeonMission,
            SendOp.DungeonMission,
        }));
        Assert.That(stage2Pre[1][2], Is.EqualTo(4)); // SetAbandon
        Assert.That(stage2Pre[1][3], Is.EqualTo(1)); // enabled = true
        Assert.That(stage2Pre[2][2], Is.EqualTo(3)); // Stage
        Assert.That(stage2Pre[2][3], Is.EqualTo(1)); // stage = 1 (ended)

        // Returning to stage 1 where GiveUpEnabled is still false clears the give-up flag without recreating stage.
        lobby.DungeonRoomRecord.State = DungeonState.None;
        MoveTo(stage1);
        test.Session.SendFieldEnter(true);
        List<byte[]> backPre = test.TakeSent();

        Assert.That(backPre.Select(TestGameSession.Op).ToArray(), Is.EqualTo(new[] {
            SendOp.RequestFieldEnter,
            SendOp.DungeonMission,
        }));
        Assert.That(backPre[1][2], Is.EqualTo(4)); // SetAbandon
        Assert.That(backPre[1][3], Is.EqualTo(0)); // enabled = false
    }
}
