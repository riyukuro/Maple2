using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;

namespace Maple2.Server.Tests.Game;

// The enter states (FieldEntrance) are worked out again when a clear changes them: a room that needs another room's
// clear opens once that room is cleared, in the same session. The client keeps the table the server sends
// (FieldEntrance result 0, CSceneStateGame::OnFieldEntrance, scenestategame.cpp:2366), so it learns a new state
// only from the server.
public class DungeonEnterLimitRefreshTests {
    private const int First = 26001001;
    private const int Next = 26002001;

    private TestGameSession test = null!;

    private void ClearFirst() {
        test = new TestGameSession();
        DungeonRoomMetadata first = TestGameSession.DungeonRoom(First, 90000301) with { GroupType = DungeonGroupType.normal };
        DungeonRoomMetadata next = TestGameSession.DungeonRoom(Next, 90000302) with { GroupType = DungeonGroupType.normal };
        next = next with { Limit = next.Limit with { ClearDungeonIds = [First] } };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [First] = first, [Next] = next }));
        test.SetTable(new DungeonConfigTable(new Dictionary<int, int>(),
            new Dictionary<int, DungeonMissionRankMetadata> { [1] = new(1, string.Empty, 100, []) }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.Start();
        Assert.That(test.Session.Player.Value.Character.DungeonEnterLimits[Next], Is.EqualTo(DungeonEnterLimit.DungeonClear));

        DungeonRoomRecord record = test.EnterDungeon(first);
        record.UserResults[test.CharacterId] = test.Session.Dungeon.UserRecord!;
        test.TakeSent();
        ((DungeonFieldManager) test.Session.Field!).ChangeState(DungeonState.Clear);
    }

    [Test]
    public void AClearOpensTheRoomThatNeedsIt() {
        ClearFirst();

        Assert.That(test.Session.Player.Value.Character.DungeonEnterLimits[Next], Is.EqualTo(DungeonEnterLimit.Rookie));
        Assert.That(test.TakeSentOps(), Does.Contain(SendOp.FieldEntrance));
    }

    [Test]
    public void AfterTheClearTheNextRoomIsNotRefused() {
        ClearFirst();
        test.TakeSent();

        test.Session.Dungeon.CreateDungeonRoom(Next, withParty: false);

        Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.FieldEntrance));
    }
}
