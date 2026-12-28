using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.File.Ingest;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// The result of a room reaches its players in every field of the room (DungeonFieldManager.ChangeState): a member
// who waits in the lobby while the stage is cleared gets the clear, on the lobby's own thread (its queued field
// actions), and a fail likewise. A player in no field of the room gets nothing.
public class DungeonOtherFieldResultTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int RoomId = 25004001;
    private const int LobbyMapId = 90000301;
    private const int StageMapId = 90000302;
    private const int QuestId = 91000001;

    private TestGameSession test = null!;
    private DungeonFieldManager lobby = null!;
    private DungeonFieldManager stage = null!;
    private Quest quest = null!;

    // The player stands in the lobby of a room whose stage is a second field of the room.
    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(RoomId, LobbyMapId) with {
            GroupType = DungeonGroupType.normal,
            FieldIds = [LobbyMapId, StageMapId],
        };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [RoomId] = room }));
        test.SetTable(new DungeonConfigTable(new Dictionary<int, int>(),
            new Dictionary<int, DungeonMissionRankMetadata> { [1] = new(1, string.Empty, 100, []) }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.Start();
        ConditionMetadata clear = new(ConditionType.dungeon_clear, 1, new[] { RoomId.ToString() }.ConvertCodes(), new string[0].ConvertCodes());
        quest = test.StartQuest(TestGameSession.QuestData(QuestId) with { Conditions = [clear] });
        DungeonRoomRecord record = test.EnterDungeon(room);
        record.UserResults[test.CharacterId] = test.Session.Dungeon.UserRecord!;
        lobby = (DungeonFieldManager) test.Session.Field!;
        stage = test.AddRoomField(StageMapId);
        typeof(FieldManager).GetField("<DungeonId>k__BackingField", Any)!.SetValue(stage, RoomId);
        test.TakeSent();
    }

    // The stage is cleared while the player waits in the lobby: the clear is the lobby thread's work, and counts once.
    [Test]
    public void AClearReachesAPlayerInTheLobby() {
        stage.ChangeState(DungeonState.Clear);
        int queued = quest.Conditions[0].Counter;
        lobby.RunFieldActions();
        lobby.RunFieldActions();

        Assert.That((queued, quest.Conditions[0].Counter), Is.EqualTo((0, 1)));
        Assert.That(test.TakeSentOps().Count(op => op == SendOp.DungeonReward), Is.EqualTo(1));
    }

    // The stage fails while the player waits in the lobby: the fail reaches the player.
    [Test]
    public void AFailReachesAPlayerInTheLobby() {
        stage.ChangeState(DungeonState.Fail);
        lobby.RunFieldActions();
        test.Session.Dungeon.SendHeldResult(); // it waits for the photo (DungeonClosingPhotoTests)

        Assert.That(test.TakeSentOps().Count(op => op == SendOp.DungeonReward), Is.EqualTo(1));
    }

    // The play-time mission the clear scores reaches the player in the lobby too, on the lobby's thread and before
    // the result. Before, only the players of the field that took the result got the mission update.
    [Test]
    public void ThePlayTimeScoreReachesAPlayerInTheLobby() {
        var metadata = new DungeonMissionMetadata(1, DungeonMissionType.PlayTime, [], long.MaxValue, 100, 1, false);
        test.Session.Dungeon.UserRecord!.Missions[metadata.Id] = new DungeonMission(metadata);

        stage.ChangeState(DungeonState.Clear);
        int queued = test.TakeSentOps().Count(op => op == SendOp.DungeonMission);
        lobby.RunFieldActions();
        lobby.RunFieldActions();
        List<SendOp> sent = test.TakeSentOps();

        Assert.That((queued, sent.Count(op => op == SendOp.DungeonMission)), Is.EqualTo((0, 2)));
        Assert.That(sent.IndexOf(SendOp.DungeonMission), Is.LessThan(sent.IndexOf(SendOp.DungeonReward)));
    }

    // A player who left the room (in no field of it) gets no clear.
    [Test]
    public void APlayerWhoLeftTheRoomGetsNothing() {
        lobby.Players.Clear();

        stage.ChangeState(DungeonState.Clear);
        lobby.RunFieldActions();

        Assert.That(quest.Conditions[0].Counter, Is.Zero);
        Assert.That(test.TakeSentOps().Count(op => op == SendOp.DungeonReward), Is.Zero);
    }
}
