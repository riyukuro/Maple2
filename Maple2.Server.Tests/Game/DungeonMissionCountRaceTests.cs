using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;

namespace Maple2.Server.Tests.Game;

// The room's missions are counted from several threads (a field thread per room field, and the hits counted where
// the skill packet is handled): a party mission of a player's record counts every player's steps, so one record is
// counted from several threads, and no count is lost.
public class DungeonMissionCountRaceTests {
    private const int Threads = 4;
    private const int Counts = 8000; // Threads * Counts stays below the short counter's maximum

    [Test]
    public void CountsFromSeveralThreadsAreAllKept() {
        var room = new DungeonRoomRecord(TestGameSession.DungeonRoom(90000300, 90000301));
        var metadata = new DungeonMissionMetadata(1, DungeonMissionType.DeathCount, [], 0, short.MaxValue, short.MaxValue, false);
        var mission = new DungeonMission(metadata);
        var user = new DungeonUserRecord(90000300, 1);
        user.Missions[metadata.Id] = mission;
        room.UserResults[1] = user;

        using var start = new Barrier(Threads);
        Task[] tasks = Enumerable.Range(0, Threads).Select(_ => Task.Factory.StartNew(() => {
            start.SignalAndWait();
            for (int i = 0; i < Counts; i++) {
                DungeonFieldManager.CountMissions(room, 1, m => m.AddCount());
            }
        }, TaskCreationOptions.LongRunning)).ToArray();
        Task.WaitAll(tasks);

        Assert.That((int) mission.Counter, Is.EqualTo(Threads * Counts));
    }
}
