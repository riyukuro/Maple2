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
using Maple2.Server.Game.Manager.Field;

namespace Maple2.Server.Tests.Game;

// The original server sends RoomDungeon mode 7 (RewardNotice) with (kind=1, value=0) on clear reward grant, and
// RoomStageDungeon mode 1 (Clear) as 5 body bytes (01 00 00 00 00), matching both KMS2 and GMS2 wire format.
public class DungeonClearWireTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int RoomId = 20014002;
    private const int LobbyMapId = 50000001;
    private const int StageMapId = 2000311;

    private TestGameSession test = null!;
    private DungeonFieldManager stage = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(RoomId, LobbyMapId) with {
            GroupType = DungeonGroupType.normal,
            FieldIds = [StageMapId],
            Reward = TestGameSession.DungeonRoom(RoomId, LobbyMapId).Reward with {
                Count = 30,
                SubRewardCount = 10,
            },
        };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [RoomId] = room }));
        test.SetTable(new DungeonConfigTable(new Dictionary<int, int>(), new Dictionary<int, DungeonMissionRankMetadata>()));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.Start();
        DungeonRoomRecord record = test.EnterDungeon(room);
        record.State = DungeonState.Clear;
        stage = test.AddRoomField(StageMapId);
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(stage,
            new InstanceFieldMetadata(StageMapId, InstanceType.none, 0, false, 0, false, 0, 0, 0, 0));
        test.Session.Field = stage;
        test.TakeSent();
    }

    [Test]
    public void CompleteDungeon_RewardNoticeKind1CarriesValueZero() {
        test.Session.Dungeon.CompleteDungeon(DateTime.Now.ToEpochSeconds());
        byte[]? notice = test.TakeSent().FirstOrDefault(p => TestGameSession.Op(p) == SendOp.RoomDungeon && p.Length >= 3 && p[2] == 7);

        Assert.That(notice, Is.Not.Null);
        var reader = new ByteReader(notice!, 2);
        Assert.That(reader.ReadByte(), Is.EqualTo(7));
        Assert.That(reader.ReadByte(), Is.EqualTo((byte) DungeonRoomModify.GiveReward));
        Assert.That(reader.ReadInt(), Is.EqualTo(0));
    }

    [Test]
    public void LeaveStage_SendsFiveByteRoomStageDungeonClear() {
        test.Session.Dungeon.LeaveStage();
        byte[]? clear = test.TakeSent().FirstOrDefault(p => TestGameSession.Op(p) == SendOp.RoomStageDungeon);

        Assert.That(clear, Is.Not.Null);
        Assert.That(clear!.AsSpan(2).ToArray(), Is.EqualTo(new byte[] { 1, 0, 0, 0, 0 }));
    }
}
