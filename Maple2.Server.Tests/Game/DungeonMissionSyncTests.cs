using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;

namespace Maple2.Server.Tests.Game;

// The original server sends DungeonMission mode 3 (Stage 1) followed by mode 2 (OnSyncMissions) carrying all
// missions in Load order with real Unix epoch start/end timestamps on PlayTime missions (both met and missed
// limits), and omits mode 2 when the room has no missions.
public class DungeonMissionSyncTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int RoomId = 20014002;
    private const int LobbyMapId = 50000001;
    private const int StageMapId = 2000311;

    private TestGameSession test = null!;
    private DungeonFieldManager stage = null!;

    private void Setup(bool withMissions) {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(RoomId, LobbyMapId) with {
            GroupType = DungeonGroupType.normal,
            FieldIds = [StageMapId],
            PartyMissions = withMissions ? [101, 102] : [],
            UserMissions = withMissions ? [103] : [],
        };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [RoomId] = room }));
        test.SetTable(new DungeonMissionTable(new Dictionary<int, DungeonMissionMetadata> {
            [101] = new(101, DungeonMissionType.PlayTime, [], 600, 350, 1, false),
            [102] = new(102, DungeonMissionType.PlayTime, [], 10, 200, 1, false),
            [103] = new(103, DungeonMissionType.DamageToNpc, [1000], 0, 150, 1, false),
        }));
        test.SetTable(new DungeonConfigTable(new Dictionary<int, int>(),
            new Dictionary<int, DungeonMissionRankMetadata> { [1] = new(1, string.Empty, 700, []) }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.Start();
        DungeonRoomRecord record = test.EnterDungeon(room);
        record.UserResults[test.CharacterId] = test.Session.Dungeon.UserRecord!;
        if (withMissions) {
            DungeonManager.FillMissions(test.Session.Dungeon.UserRecord!, room.PartyMissions, room.UserMissions,
                test.TableMetadata.DungeonMissionTable.Missions);
        }
        stage = test.AddRoomField(StageMapId);
        typeof(FieldManager).GetField("<DungeonId>k__BackingField", Any)!.SetValue(stage, RoomId);
        stage.Players[test.Session.Player.ObjectId] = test.Session.Player;
        test.Session.Field = stage;
        test.TakeSent();
    }

    [Test]
    public void Clear_SendsStage1ThenMode2SyncWithRealPlayTimeTimestamps() {
        Setup(withMissions: true);
        long nowEpoch = DateTime.Now.ToEpochSeconds();
        // Simulate a 31-second run: StartTick is 31_000 ms before FieldTick.
        long fieldTick = 500_000;
        typeof(FieldManager).GetProperty(nameof(FieldManager.FieldTick))!.SetValue(stage, fieldTick);
        stage.DungeonRoomRecord.Start(fieldTick - 31_000);

        stage.ChangeState(DungeonState.Clear);
        List<byte[]> sent = test.TakeSent();
        List<byte[]> missionPackets = sent.Where(p => TestGameSession.Op(p) == SendOp.DungeonMission).ToList();
        int stageIndex = sent.FindIndex(p => TestGameSession.Op(p) == SendOp.DungeonMission && p[2] == 3);
        int syncIndex = sent.FindIndex(p => TestGameSession.Op(p) == SendOp.DungeonMission && p[2] == 2);
        int rewardIndex = sent.FindIndex(p => TestGameSession.Op(p) == SendOp.DungeonReward);

        Assert.That(missionPackets.Select(p => p[2]).ToArray(), Is.EqualTo(new byte[] { 3, 2 }));
        Assert.That(stageIndex, Is.LessThan(syncIndex));
        Assert.That(syncIndex, Is.LessThan(rewardIndex));

        var reader = new ByteReader(missionPackets[1], 2);
        Assert.That(reader.ReadByte(), Is.EqualTo(2)); // mode 2: Sync
        Assert.That(reader.ReadInt(), Is.EqualTo(3));  // all 3 missions in Load order

        // Mission 101 (PlayTime, <= 600s -> scored 350, real epoch timestamps).
        Assert.That(reader.ReadInt(), Is.EqualTo(101));
        Assert.That(reader.ReadShort(), Is.EqualTo(350));
        long start1 = reader.ReadLong();
        long end1 = reader.ReadLong();
        Assert.That(end1, Is.InRange(nowEpoch - 2, nowEpoch + 5));
        Assert.That(end1 - start1, Is.EqualTo(31));

        // Mission 102 (PlayTime, > 10s -> score 0, still carries real epoch timestamps).
        Assert.That(reader.ReadInt(), Is.EqualTo(102));
        Assert.That(reader.ReadShort(), Is.EqualTo(0));
        long start2 = reader.ReadLong();
        long end2 = reader.ReadLong();
        Assert.That((start2, end2), Is.EqualTo((start1, end1)));

        // Mission 103 (DamageToNpc: id, score, counter).
        Assert.That(reader.ReadInt(), Is.EqualTo(103));
        Assert.That(reader.ReadShort(), Is.EqualTo(0));
        Assert.That(reader.ReadShort(), Is.EqualTo(0));
        Assert.That(reader.Position, Is.EqualTo(missionPackets[1].Length));
    }

    [Test]
    public void Clear_WithoutMissions_SendsStage1OnlyAndNoMode2Sync() {
        Setup(withMissions: false);

        stage.ChangeState(DungeonState.Clear);
        List<byte[]> missionPackets = test.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.DungeonMission).ToList();

        Assert.That(missionPackets.Select(p => p[2]).ToArray(), Is.EqualTo(new byte[] { 3 }));
    }
}
