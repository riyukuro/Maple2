using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Context;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.Manager;

// The reward counts with the numbers of the global client's room table: the raids share one weekly count (row 1006:
// 30 a week from Friday, 15 a day) and have no period of their own (dayOfWeeks without a day), and the rooms of the
// limitEnter play type are entered once a day for the account. A clear pays while the count lasts, once per room run,
// in whichever room it was, also after a login.
public class DungeonSharedCountTests {
    private const int Shared = 1006, FirstRaid = 23031002, SecondRaid = 23032002, Daily = 29001001;
    private const int Meso = 12000;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession test = null!;
    private GameSession session => test.Session;

    private static DungeonRoomMetadata Raid(int id) {
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(id, 90000401, rewardCount: 0);
        return room with {
            GroupType = DungeonGroupType.raid,
            Reward = room.Reward with { Meso = Meso, UnionRewardId = Shared },
        };
    }

    private static DungeonRoomMetadata SharedRow() {
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Shared, 0, rewardCount: 30);
        return room with { CooldownValue = 6, Reward = room.Reward with { SubRewardCount = 15 } };
    }

    private static DungeonRoomMetadata DailyRoom() {
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Daily, 90000401, rewardCount: 1);
        return room with {
            CooldownType = DungeonCooldownType.nextDay,
            GroupType = DungeonGroupType.vip,
            LimitEnter = true,
            Reward = room.Reward with { Meso = Meso, AccountWide = true },
        };
    }

    private void Start(params DungeonRecord[] stored) {
        test = new TestGameSession();
        test.SetTable(new DungeonRoomTable(new[] { SharedRow(), Raid(FirstRaid), Raid(SecondRaid), DailyRoom() }.ToDictionary(room => room.Id)));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.SetServerTable(new GlobalDropItemBoxTable(new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>>(),
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        var empty = new Dictionary<int, SeasonDataTable.Entry>();
        test.SetTable(new SeasonDataTable(empty, empty, empty, empty, empty, empty, empty, empty, empty));
        test.SetTable(new DungeonRoundDataTable(new Dictionary<int, DungeonRoundMetadata[]>()));
        test.SetTable(new DungeonConfigTable(new Dictionary<int, int>(), new Dictionary<int, DungeonMissionRankMetadata>()));
        using (GameStorage.Request db = test.Storage.Context()) {
            foreach (DungeonRecord record in stored) {
                Assert.That(db.CreateDungeonRecord(record, test.CharacterId), Is.Not.Null);
            }
        }
        test.Start();
        session.Party = (PartyManager) RuntimeHelpers.GetUninitializedObject(typeof(PartyManager));
    }

    // A new run of the room, up to its clear.
    private DungeonFieldManager Enter(int dungeonId) {
        DungeonRoomRecord record = test.EnterDungeon(test.TableMetadata.DungeonRoomTable.Entries[dungeonId]);
        var field = (DungeonFieldManager) session.Field!;
        typeof(DungeonFieldManager).GetField("resultLogger", Any)!.SetValue(field, Serilog.Log.Logger);
        record.UserResults[test.CharacterId] = session.Dungeon.UserRecord!;
        record.SetFirstUser(test.CharacterId);
        return field;
    }

    private void Clear(int dungeonId) => Enter(dungeonId).ChangeState(DungeonState.Clear, showResult: false);

    private (int Week, int Day) SharedCount() =>
        (session.Dungeon.Records[Shared].UnionClears, session.Dungeon.Records[Shared].UnionSubClears);

    private static DungeonRecord Taken(int week, int day) => new(Shared) {
        UnionClears = (byte) week,
        UnionSubClears = (byte) day,
        TotalClears = week,
        ClearTimestamp = DateTime.Now.ToEpochSeconds(),
        UnionCooldownTimestamp = WeekEnd(),
        UnionSubCooldownTimestamp = DateTime.Today.AddDays(1).ToEpochSeconds(),
    };

    private static long WeekEnd() {
        DateTime day = DateTime.Today.AddDays(1);
        while (day.DayOfWeek != DayOfWeek.Friday) {
            day = day.AddDays(1);
        }
        return day.ToEpochSeconds();
    }

    [Test]
    public void TwoRaids_CountOnTheirSharedRow_UntilFriday() {
        Start();
        Clear(FirstRaid);
        Clear(SecondRaid);

        DungeonRecord shared = session.Dungeon.Records[Shared];
        Assert.Multiple(() => {
            Assert.That(SharedCount(), Is.EqualTo((2, 2)));
            Assert.That(shared.UnionCooldownTimestamp, Is.EqualTo(WeekEnd()));
            Assert.That(session.Currency.Meso, Is.EqualTo(2 * Meso));
            Assert.That(session.Dungeon.Records[FirstRaid].UnionClears, Is.Zero, "a raid has no count of its own");
            Assert.That(session.Dungeon.Records[FirstRaid].TotalClears, Is.EqualTo(1));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The room's trigger ends the run a second time.
    [Test]
    public void ARunClearedTwice_PaysOnce() {
        Start();
        DungeonFieldManager field = Enter(FirstRaid);
        field.ChangeState(DungeonState.Clear, showResult: false);
        field.ChangeState(DungeonState.Clear, showResult: false);

        Assert.That((session.Currency.Meso, SharedCount()), Is.EqualTo(((long) Meso, (1, 1))));
    }

    // The counts come from the storage at the login. The last one is taken in one raid, and the other pays nothing.
    [TestCase(14, 14, TestName = "AfterALogin_TheDaysLastCount_IsPaidInOneRaidOnly")]
    [TestCase(29, 3, TestName = "AfterALogin_TheWeeksLastCount_IsPaidInOneRaidOnly")]
    public void TheLastCount_IsPaidInOneRaidOnly(int week, int day) {
        Start(Taken(week, day));
        Assert.That(SharedCount(), Is.EqualTo((week, day)), "loaded");

        Clear(FirstRaid);
        Clear(SecondRaid);

        Assert.That((session.Currency.Meso, SharedCount()), Is.EqualTo(((long) Meso, (week + 1, day + 1))));
        using var context = new Ms2Context(test.Options);
        Assert.That(context.DungeonRecord.AsNoTracking().Single(row => row.DungeonId == Shared).CurrentClears, Is.EqualTo(week + 1), "stored");
    }

    // The whole week's count taken, and the week over: it starts again.
    [Test]
    public void AfterFriday_TheCountStartsAgain() {
        DungeonRecord full = Taken(30, 15);
        full.UnionCooldownTimestamp = full.UnionSubCooldownTimestamp = DateTime.Today.ToEpochSeconds();
        Start(full);

        Clear(FirstRaid);

        Assert.That((session.Currency.Meso, SharedCount()), Is.EqualTo(((long) Meso, (1, 1))));
    }

    // The room limits the entry itself: after the day's run the server lets nobody in until the next day.
    [Test]
    public void ALimitedRoom_IsEnteredOnceADay() {
        Start();
        DungeonRoomMetadata room = test.TableMetadata.DungeonRoomTable.Entries[Daily];
        Assert.That(session.Dungeon.HasEnterCountLeft(room), Is.True);

        Clear(Daily);

        Assert.That(session.Dungeon.HasEnterCountLeft(room), Is.False);
        Assert.That(session.Dungeon.Records[Daily].UnionCooldownTimestamp, Is.EqualTo(DateTime.Today.AddDays(1).ToEpochSeconds()));
        session.Dungeon.Records[Daily].UnionCooldownTimestamp = DateTime.Now.ToEpochSeconds();
        Assert.That(session.Dungeon.HasEnterCountLeft(room), Is.True, "the next day");
    }
}
